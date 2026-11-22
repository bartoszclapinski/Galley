using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Galley.Core.Agents;
using Galley.Core.Events;

namespace Galley.Agents.Cursor;

public sealed record CursorOptions
{
    /// <summary>
    /// The Cursor CLI: "agent" (found on PATH), a path to its launcher (agent.cmd / cursor-agent) or to
    /// its install directory.
    /// </summary>
    public string ExecutablePath { get; init; } = "agent";

    /// <summary>
    /// Extra tools the agent may use, in Galley's (Claude Code) syntax, e.g. "Bash(python:*)". Shell rules
    /// become Cursor's "Shell(python)"; file tools need no rule (Cursor edits files in its workspace).
    /// </summary>
    public IReadOnlyList<string> AllowedTools { get; init; } = [];
}

/// <summary>
/// Runs the Cursor CLI headless (<c>agent -p --output-format stream-json</c>) on the owner's Cursor plan
/// and translates its output into run events. Never uses --force: shell commands run only when allowed.
/// <para>
/// On Windows the Cursor CLI cannot be confined to a directory (its sandbox needs macOS or Linux, and its
/// file tools ignore Read/Write rules). So Galley watches every file operation in the stream: the first
/// one outside the run's worktree stops the agent at once and fails the run, naming the paths. That does
/// not undo the first operation, but nothing outside the worktree goes unnoticed.
/// </para>
/// </summary>
public sealed class CursorAdapter(CursorOptions options) : IAgentAdapter
{
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public string Name => "cursor";

    public async IAsyncEnumerable<RunEvent> RunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (request.McpConfigPath is not null)
        {
            yield return Failed(request.RunId, "The Assistant runs on Claude Code for now; Cursor cannot be limited to Galley's tools yet.");
            yield break;
        }

        var translator = new CursorStreamTranslator(request.RunId);
        var command = CursorCli.Locate(options.ExecutablePath);
        using var process = new Process { StartInfo = BuildStartInfo(request, command) };

        var stderr = new StringBuilder();
        process.ErrorDataReceived += (_, e) =>
        {
            lock (stderr)
            {
                if (e.Data is not null && stderr.Length < 4000)
                {
                    stderr.AppendLine(e.Data);
                }
            }
        };

        using var permissions = request.ReadOnly ? null : PermissionsFile.Write(request.WorkingDirectory, CursorPermissions(options.AllowedTools));

        if (!TryStart(process, out var startError))
        {
            yield return Failed(request.RunId, $"Could not start the Cursor CLI '{command.FileName}': {startError}");
            yield break;
        }

        process.BeginErrorReadLine();
        await process.StandardInput.WriteAsync(BuildPrompt(request));
        process.StandardInput.Close(); // one prompt per run

        await using var nativeLog = OpenNativeLog(request.NativeLogPath);
        await using var stop = cancellationToken.Register(() => KillTree(process));

        var outside = new List<string>();
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (nativeLog is not null)
            {
                await nativeLog.WriteLineAsync(line);
                await nativeLog.FlushAsync(CancellationToken.None);
            }

            foreach (var @event in translator.Translate(line))
            {
                if (outside.Count > 0)
                {
                    continue; // the run is being stopped; nothing more is taken from the agent
                }

                yield return @event;
                if (@event is ToolCall call && Workspace.PathsOutside(call.InputJson, request.WorkingDirectory) is { Count: > 0 } paths)
                {
                    outside.AddRange(paths);
                    KillTree(process);
                }
            }
        }

        await process.WaitForExitAsync(CancellationToken.None);

        if (outside.Count > 0)
        {
            yield return Failed(request.RunId,
                $"Stopped: the agent reached outside its worktree ({string.Join(", ", outside.Distinct())}). Check those paths.");
        }
        else if (cancellationToken.IsCancellationRequested)
        {
            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Stopped };
        }
        else if (!translator.SawResult)
        {
            string tail;
            lock (stderr)
            {
                tail = stderr.ToString().Trim();
            }

            yield return Failed(request.RunId, $"Cursor CLI exited with code {process.ExitCode} without a result. {tail}".Trim());
        }
    }

    internal ProcessStartInfo BuildStartInfo(AgentRunRequest request, CursorCommand command)
    {
        var info = new ProcessStartInfo(command.FileName)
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
        info.Environment["CURSOR_INVOKED_AS"] = "agent";

        foreach (var arg in command.Prefix)
        {
            info.ArgumentList.Add(arg);
        }

        // The prompt comes on stdin: a command line on Windows holds only about 8,000 characters.
        foreach (var arg in (string[])["-p", "--output-format", "stream-json", "--trust", "--workspace", request.WorkingDirectory])
        {
            info.ArgumentList.Add(arg);
        }

        if (request.Model is not null)
        {
            info.ArgumentList.Add("--model");
            info.ArgumentList.Add(request.Model);
        }

        if (request.ReadOnly)
        {
            info.ArgumentList.Add("--mode");
            info.ArgumentList.Add("ask");
        }

        return info;
    }

    /// <summary>
    /// The task, the rule to stay inside the worktree (Cursor cannot be confined on Windows), and for a
    /// structured answer the schema (Cursor has no flag for it).
    /// </summary>
    internal static string BuildPrompt(AgentRunRequest request)
    {
        var prompt = request.Prompt
            + "\n\nGalley's instructions here take precedence over any personal or editor rules you may have:"
            + " do not add language feedback, greetings or other personal-style additions to your answers."
            + $"\n\nWork only inside the current directory ({request.WorkingDirectory}). Do not read, search, write or delete"
            + " anything outside it: Galley stops the run at the first file operation outside this directory.";
        return request.OutputSchema is null
            ? prompt
            : prompt + "\n\nAnswer with a single JSON object and nothing else (no prose, no code fence). It must follow this JSON Schema:\n"
              + request.OutputSchema;
    }

    /// <summary>"Bash(python:*)" → "Shell(python)"; "Bash(dotnet test:*)" → "Shell(dotnet test)". Other tools need no rule.</summary>
    internal static IReadOnlyList<string> CursorPermissions(IEnumerable<string> claudeTools) =>
        claudeTools
            .Select(t => t.Trim())
            .Where(t => t.StartsWith("Bash(", StringComparison.Ordinal) && t.EndsWith(')'))
            .Select(t => t["Bash(".Length..^1])
            .Select(c => c.EndsWith(":*", StringComparison.Ordinal) ? c[..^2] : c)
            .Where(c => c.Length > 0)
            .Select(c => $"Shell({c})")
            .Distinct()
            .ToList();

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
}

/// <summary>
/// The run's shell permissions, written to <c>.cursor/cli.json</c> in the worktree for the time of the run
/// and removed afterwards (before Galley commits), so they never end up in the pull request. A file the
/// project already had is restored as it was.
/// </summary>
internal sealed class PermissionsFile : IDisposable
{
    private readonly string _path;
    private readonly string? _original;
    private readonly bool _createdDirectory;

    private PermissionsFile(string path, string? original, bool createdDirectory)
    {
        _path = path;
        _original = original;
        _createdDirectory = createdDirectory;
    }

    public static PermissionsFile Write(string workingDirectory, IReadOnlyList<string> allow)
    {
        var directory = Path.Combine(workingDirectory, ".cursor");
        var createdDirectory = !Directory.Exists(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "cli.json");
        var original = File.Exists(path) ? File.ReadAllText(path) : null;
        var json = JsonSerializer.Serialize(new { permissions = new { allow, deny = DenyRules(original) } });
        File.WriteAllText(path, json);
        return new PermissionsFile(path, original, createdDirectory);
    }

    /// <summary>What the project's own file forbids: that stays forbidden while Galley's allow list is in place.</summary>
    private static IReadOnlyList<string> DenyRules(string? original)
    {
        if (original is null)
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(original);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("permissions", out var permissions) && permissions.ValueKind == JsonValueKind.Object
                && permissions.TryGetProperty("deny", out var deny) && deny.ValueKind == JsonValueKind.Array
                    ? deny.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString()!).ToList()
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public void Dispose()
    {
        try
        {
            if (_original is not null)
            {
                File.WriteAllText(_path, _original);
                return;
            }

            File.Delete(_path);
            var directory = Path.GetDirectoryName(_path)!;
            if (_createdDirectory && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (IOException)
        {
            // best effort; the file is visible in the run's changes if it stays
        }
    }
}
