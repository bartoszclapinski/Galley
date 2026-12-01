using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Galley.Core.Agents;
using Galley.Core.Events;

namespace Galley.Agents.ClaudeCode;

public sealed record ClaudeCodeOptions
{
    /// <summary>Path to the claude executable; "claude" means: find it on PATH.</summary>
    public string ExecutablePath { get; init; } = "claude";

    /// <summary>Claude Code permission mode. Never a mode that bypasses permissions.</summary>
    public string PermissionMode { get; init; } = "acceptEdits";

    /// <summary>
    /// Extra tools the agent may use without asking, in Claude Code syntax, e.g. "Bash(dotnet test:*)".
    /// None by default: with acceptEdits Claude Code reads and edits freely inside its working directory
    /// (the run's worktree) and is refused anything outside it. A bare "Read" or "Edit" here would allow
    /// every path on the machine, so Galley never adds them.
    /// </summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];

    /// <summary>
    /// Run without the owner's personal Claude Code setup: no user settings (language, default model, plugins,
    /// permissions, hooks), no user MCP servers (e.g. Gmail or Drive connectors), no skills or slash commands.
    /// The project's own settings and CLAUDE.md still apply. On by default, so runs do not depend on who
    /// started them and can be compared.
    /// </summary>
    public bool Isolated { get; init; } = true;

    /// <summary>
    /// How long a run that is being stopped gets to end by itself after it was asked to interrupt, before its
    /// process is killed. An interrupted Claude Code still reports what the run cost; a killed one reports nothing.
    /// </summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>
/// Runs Claude Code headless (stream-json in and out) and translates its output into run events.
/// </summary>
public sealed class ClaudeCodeAdapter(ClaudeCodeOptions options) : IAgentAdapter
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly string[] ReadOnlyTools = ["Read", "Grep", "Glob"];

    /// <summary>
    /// Where Claude Code keeps its own record of the sessions run in a directory (transcripts for --resume):
    /// ~/.claude/projects/&lt;the path with every character that is not a letter or digit turned into "-"&gt;,
    /// e.g. C:\w\T-1 → C--w-T-1. Galley has its own copy of every run's output, so after the worktree is gone
    /// this is only a leftover on the system drive.
    /// (Claude Code shortens names over 200 characters and adds a hash; such a path is then simply not found here.)
    /// </summary>
    public static string SessionRecords(string workingDirectory, string? configDirectory = null)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        var name = new string(full.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        var home = configDirectory
            ?? (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } set ? set
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"));
        return Path.Combine(home, "projects", name);
    }

    public string Name => "claude-code";

    public async IAsyncEnumerable<RunEvent> RunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var translator = new ClaudeStreamTranslator(request.RunId);
        using var process = new Process { StartInfo = BuildStartInfo(request, Guid.NewGuid()) };

        var stderr = new StderrTail();
        process.ErrorDataReceived += (_, e) => stderr.Add(e.Data);

        if (!TryStart(process, out var startError))
        {
            yield return Failed(request.RunId, $"Could not start '{options.ExecutablePath}': {startError}");
            yield break;
        }

        // Whatever happens below (a log that cannot be written, a broken pipe, a consumer that stops reading):
        // the agent does not go on working and spending with nobody reading it.
        using var guard = new KillOnDispose(process);
        process.BeginErrorReadLine();
        await SendPromptAsync(process, request.Prompt);

        await using var nativeLog = OpenNativeLog(request.NativeLogPath);
        // Stopping asks Claude Code to interrupt first: it then ends its turn and prints its result line, which is
        // the only place the run's cost is reported. A killed process reports nothing, and money that is not
        // reported is not counted against any budget. The kill follows if it does not end in time.
        await using var stop = cancellationToken.Register(() => _ = InterruptThenKillAsync(process, options.StopGrace));

        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (nativeLog is not null)
            {
                await nativeLog.WriteLineAsync(line);
                await nativeLog.FlushAsync(CancellationToken.None);
            }

            foreach (var @event in translator.Translate(line))
            {
                if (@event is RunFinished && cancellationToken.IsCancellationRequested)
                {
                    continue; // the interrupted turn's own ending; this run ends as stopped, below
                }

                yield return @event;
            }

            if (translator.SawResult)
            {
                CloseInput(process); // the one turn is over: with its input closed Claude Code exits
            }
        }

        await process.WaitForExitAsync(CancellationToken.None);

        if (cancellationToken.IsCancellationRequested)
        {
            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Stopped };
        }
        else if (!translator.SawResult)
        {
            yield return Failed(request.RunId, $"Claude Code exited with code {process.ExitCode} without a result. {stderr}".Trim());
        }
    }

    internal ProcessStartInfo BuildStartInfo(AgentRunRequest request, Guid sessionId)
    {
        var info = new ProcessStartInfo(options.ExecutablePath)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // Read-only or MCP-only: only those tools exist in the session at all, and anything else is refused without asking.
        var restricted = request.ReadOnly || request.McpConfigPath is not null;
        foreach (var arg in (string[])["-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
                     request.ResumeSessionId is null ? "--session-id" : "--resume", request.ResumeSessionId ?? sessionId.ToString(),
                     "--permission-mode", restricted ? "dontAsk" : options.PermissionMode])
        {
            info.ArgumentList.Add(arg);
        }

        if (options.Isolated)
        {
            // A session that only reads or only uses Galley's tools (the reviewer, the Assistant, a retro) loads no
            // settings at all: its folder may be a worktree an agent wrote to, and a hook in a settings file there is
            // a command Claude Code runs by itself, whatever tools the session has. The author keeps the project's
            // settings and its CLAUDE.md; what an agent does to those files is undone after each run (ToolSettings).
            // Checked live with Claude Code 2.1.326 on 2026-12-01: with "" neither hooks nor CLAUDE.md are loaded.
            info.ArgumentList.Add("--setting-sources");
            info.ArgumentList.Add(restricted ? "" : "project,local");
            info.ArgumentList.Add("--disable-slash-commands");
        }

        if (!string.IsNullOrWhiteSpace(request.StandingRule))
        {
            info.ArgumentList.Add("--append-system-prompt");
            info.ArgumentList.Add(request.StandingRule);
        }

        if (options.Isolated || request.McpConfigPath is not null)
        {
            info.ArgumentList.Add("--strict-mcp-config"); // only the MCP servers Galley passes, if any
        }

        if (request.McpConfigPath is not null)
        {
            info.ArgumentList.Add("--mcp-config");
            info.ArgumentList.Add(request.McpConfigPath);
            // The Assistant works through Galley's tools. Of the built-in ones it gets at most reading and searching,
            // and only when there are projects to look at: no editing, no shell, in any case.
            var reads = request.ReadableDirectories.Count > 0;
            info.ArgumentList.Add("--tools");
            info.ArgumentList.Add(reads ? string.Join(",", ReadOnlyTools) : "");
            if (reads)
            {
                info.ArgumentList.Add("--add-dir"); // takes several values; the next option ends the list
                foreach (var directory in request.ReadableDirectories)
                {
                    info.ArgumentList.Add(directory);
                }
            }
        }
        else if (request.ReadOnly)
        {
            info.ArgumentList.Add("--tools");
            info.ArgumentList.Add(string.Join(",", ReadOnlyTools));
        }

        if (request.OutputSchema is not null)
        {
            info.ArgumentList.Add("--json-schema");
            info.ArgumentList.Add(request.OutputSchema);
        }

        // Galley writes a model with an effort level as "model@effort"; Claude Code takes them as two flags.
        var (model, effort) = ModelCatalog.ClaudeFlags(request.Model);
        if (model is not null)
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(model);
        }

        if (effort is not null)
        {
            info.ArgumentList.Add("--effort");
            info.ArgumentList.Add(effort);
        }

        if (request.MaxBudgetUsd is { } budget)
        {
            info.ArgumentList.Add("--max-budget-usd");
            info.ArgumentList.Add(budget.ToString(CultureInfo.InvariantCulture));
        }

        // --allowedTools takes a variable number of values, so it must stay the last option.
        if (request.McpConfigPath is not null)
        {
            info.ArgumentList.Add("--allowedTools");
            foreach (var server in McpServerNames(request.McpConfigPath))
            {
                info.ArgumentList.Add("mcp__" + server);
            }

            // Read, Grep and Glob are NOT listed here. Allowed by name they would reach every path on the machine;
            // left out, Claude Code lets them into its working directories only (the session's own folder and the
            // --add-dir projects above) and, in dontAsk mode, refuses any other path by itself.
            // Checked live with Claude Code 2.1.326 on 2026-11-30: a project file was read, a file elsewhere was refused.
        }
        else if (!request.ReadOnly && options.AllowedTools.Count > 0)
        {
            info.ArgumentList.Add("--allowedTools");
            foreach (var tool in options.AllowedTools)
            {
                info.ArgumentList.Add(tool);
            }
        }

        return info;
    }

    /// <summary>The server names in an MCP config file ("mcpServers" keys); their tools are allowed without asking.</summary>
    private static IEnumerable<string> McpServerNames(string configPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(configPath));
            return doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                ? servers.EnumerateObject().Select(s => s.Name).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [];
        }
    }

    private static async Task SendPromptAsync(Process process, string prompt)
    {
        var message = JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = prompt },
        });
        await process.StandardInput.WriteLineAsync(message);
        await process.StandardInput.FlushAsync();
        // The input stays open until the result arrives: it is how a run is asked to interrupt (see RunAsync).
    }

    private static void CloseInput(Process process)
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // closed already, or the process is gone
        }
    }

    /// <summary>Asks the session to interrupt its turn (it then reports its cost and ends), and kills it if it has not ended in time.</summary>
    private static async Task InterruptThenKillAsync(Process process, TimeSpan grace)
    {
        try
        {
            var interrupt = JsonSerializer.Serialize(new
            {
                type = "control_request",
                request_id = "galley-stop",
                request = new { subtype = "interrupt" },
            });
            await process.StandardInput.WriteLineAsync(interrupt);
            await process.StandardInput.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // no way to ask any more: the kill below ends it
            grace = TimeSpan.Zero;
        }

        try
        {
            using var waited = new CancellationTokenSource(grace);
            await process.WaitForExitAsync(waited.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException)
        {
            // did not end in time (or cannot be waited for): killed below
        }

        KillTree(process);
    }

    private static bool TryStart(Process process, out string? error)
    {
        try
        {
            process.Start();
            error = null;
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            error = e.Message;
            return false;
        }
    }

    private static StreamWriter? OpenNativeLog(string? path)
    {
        if (path is null)
        {
            return null;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        return new StreamWriter(path, append: true, Utf8);
    }

    private sealed class KillOnDispose(Process process) : IDisposable
    {
        public void Dispose() => KillTree(process);
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // already exited
        }
    }

    private static RunFinished Failed(string runId, string error) =>
        new() { RunId = runId, Outcome = RunOutcome.Failed, Error = error };

    /// <summary>Keeps the last stderr lines for error messages.</summary>
    private sealed class StderrTail
    {
        private const int MaxLines = 20;
        private readonly Queue<string> _lines = new();

        public void Add(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (_lines)
            {
                _lines.Enqueue(line);
                if (_lines.Count > MaxLines)
                {
                    _lines.Dequeue();
                }
            }
        }

        public override string ToString()
        {
            lock (_lines)
            {
                return string.Join("\n", _lines);
            }
        }
    }
}
