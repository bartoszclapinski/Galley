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
        // The Assistant: Galley's MCP tools and reading the projects, nothing else (see AssistantRules).
        var assistant = request.McpConfigPath is not null;
        string? mcpConfig = null;
        if (assistant)
        {
            try
            {
                mcpConfig = await File.ReadAllTextAsync(request.McpConfigPath!, cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                mcpConfig = null;
            }

            if (mcpConfig is null)
            {
                yield return Failed(request.RunId, $"The MCP config {request.McpConfigPath} could not be read.");
                yield break;
            }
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

        PermissionsFile? rules = null;
        PermissionsFile? servers = null;
        string? rulesError = null;
        try
        {
            rules = assistant ? PermissionsFile.Write(request.WorkingDirectory, AssistantRules.Allow(mcpConfig!), AssistantRules.Deny)
                : request.ReadOnly ? null
                : PermissionsFile.Write(request.WorkingDirectory, CursorPermissions(options.AllowedTools));
            servers = assistant ? PermissionsFile.Put(request.WorkingDirectory, "mcp.json", _ => mcpConfig!) : null;
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            rulesError = e.Message;
        }

        using var permissions = rules;
        using var mcp = servers;
        if (rulesError is not null)
        {
            // Without its rules in place the agent is not started at all.
            yield return Failed(request.RunId, $"The rules for Cursor could not be put in place in {request.WorkingDirectory}: {rulesError}");
            yield break;
        }

        if (!TryStart(process, out var startError))
        {
            yield return Failed(request.RunId, $"Could not start the Cursor CLI '{command.FileName}': {startError}");
            yield break;
        }

        // Whatever happens below, the agent does not go on working with nobody reading it. Declared after the rules
        // files, so the agent is gone before its rules are taken away.
        using var guard = new KillOnDispose(process);
        process.BeginErrorReadLine();
        await process.StandardInput.WriteAsync(BuildPrompt(request));
        process.StandardInput.Close(); // one prompt per run

        await using var nativeLog = OpenNativeLog(request.NativeLogPath);
        await using var stop = cancellationToken.Register(() => KillTree(process));

        var outside = new List<string>();
        var changing = new Dictionary<string, string>(); // the Assistant's calls of tools that change things, by call id
        string? changed = null;
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            if (nativeLog is not null)
            {
                await nativeLog.WriteLineAsync(line);
                await nativeLog.FlushAsync(CancellationToken.None);
            }

            foreach (var @event in translator.Translate(line))
            {
                if (outside.Count > 0 || changed is not null)
                {
                    continue; // the run is being stopped; nothing more is taken from the agent
                }

                yield return @event;
                if (@event is ToolCall call
                    && Workspace.PathsOutside(call.InputJson, request.WorkingDirectory, alsoInside: assistant ? request.ReadableDirectories : null) is { Count: > 0 } paths)
                {
                    outside.AddRange(paths);
                    KillTree(process);
                }
                else if (assistant && @event is ToolCall attempt && !AssistantRules.OnlyReads(translator.LastToolKind, attempt.ToolName))
                {
                    // Cursor's rules refuse what changes things; if such a call goes through, they did not hold. A tool
                    // Galley does not know counts the same: it is not passed on the guess that it only reads.
                    changing[attempt.ToolCallId] = attempt.ToolName;
                }
                else if (@event is ToolResult { IsError: false } done && changing.TryGetValue(done.ToolCallId, out var tool))
                {
                    changed = tool;
                    KillTree(process);
                }
            }
        }

        await process.WaitForExitAsync(CancellationToken.None);

        if (changed is not null && !AssistantRules.Changes(changed))
        {
            yield return Failed(request.RunId,
                $"Stopped: the Assistant used {changed}, a Cursor tool Galley does not know. On Cursor the Assistant may use Galley's own tools and "
                + "tools known to only read; anything else stops it, because Galley cannot tell what it does. "
                + $"If {changed} changes nothing it has to be added to Galley's list; until then use the Assistant on Claude Code.");
        }
        else if (changed is not null)
        {
            yield return Failed(request.RunId,
                $"Stopped: Cursor let the Assistant use {changed}, which Galley forbids it (this Cursor version did not keep to the rules). "
                + $"Check {request.WorkingDirectory} and your projects for changes, and use the Assistant on Claude Code.");
        }
        else if (outside.Count > 0)
        {
            yield return Failed(request.RunId, assistant
                ? $"Stopped: the Assistant reached outside your projects ({string.Join(", ", outside.Distinct())}). On Cursor it can only be stopped at the first such read, not kept from it."
                : $"Stopped: the agent reached outside its worktree ({string.Join(", ", outside.Distinct())}). Check those paths.");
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

        if (request.McpConfigPath is not null)
        {
            // Ask mode would also refuse Galley's own tools that only record a request; the rules in cli.json are what holds.
            info.ArgumentList.Add("--approve-mcps");
            foreach (var directory in request.ReadableDirectories)
            {
                info.ArgumentList.Add("--add-dir");
                info.ArgumentList.Add(directory);
            }
        }
        else if (request.ReadOnly)
        {
            info.ArgumentList.Add("--mode");
            info.ArgumentList.Add("ask");
        }

        if (request.ResumeSessionId is not null)
        {
            info.ArgumentList.Add("--resume");
            info.ArgumentList.Add(request.ResumeSessionId);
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
            + (request.McpConfigPath is not null
                ? "\n\nYou cannot change files or run commands here: things get done only through Galley's tools. You may read and search"
                  + (request.ReadableDirectories.Count == 0 ? " nothing on disk" : " only these directories: " + string.Join(", ", request.ReadableDirectories))
                  + ". Galley stops you at the first file operation anywhere else."
                : $"\n\nWork only inside the current directory ({request.WorkingDirectory}). Do not read, search, write or delete"
                  + " anything outside it: Galley stops the run at the first file operation outside this directory.");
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
}

/// <summary>
/// What the Assistant may do on Cursor. Cursor has no way to give a session only some tools, so Galley writes
/// rules (<c>.cursor/cli.json</c>) that forbid every write and every shell command and allow Galley's MCP
/// tools, and watches the stream: a forbidden tool that goes through anyway, or a read outside the projects,
/// stops the Assistant at once. Checked against Cursor CLI on Windows, 2026-11-23: the rules held.
/// </summary>
internal static class AssistantRules
{
    public static readonly IReadOnlyList<string> Deny = ["Write(**)", "Shell(*)", "Shell(**)"];

    private static readonly HashSet<string> ChangingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell", "Write", "Edit", "Delete", "StrReplace", "MultiEdit", "ApplyPatch", "EditNotebook", "Move", "Rename",
    };

    /// <summary>The MCP servers of the config ("mcpServers" keys): all of their tools, without asking.</summary>
    public static IReadOnlyList<string> Allow(string mcpConfigJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(mcpConfigJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                    ? servers.EnumerateObject().Select(s => $"Mcp({s.Name}:*)").ToList()
                    : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>A built-in tool of Cursor that changes files or runs commands.</summary>
    public static bool Changes(string toolName) => ChangingTools.Contains(toolName);

    /// <summary>Kinds of Cursor's tool calls known to only read (files, the list of to-dos of its own session).</summary>
    private static readonly HashSet<string> ReadingKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "readToolCall", "grepToolCall", "globToolCall", "lsToolCall", "listDirToolCall", "listToolCall", "fileSearchToolCall",
        "semSearchToolCall", "semanticSearchToolCall", "codebaseSearchToolCall", "readLintsToolCall",
        "todoToolCall", "readTodosToolCall", "updateTodosToolCall",
        "getMcpToolsToolCall", "listMcpResourcesToolCall", // asking which MCP tools there are (seen live, 2026-12-01)
    };

    /// <summary>
    /// The call is one the Assistant may make: a tool of an MCP server (Cursor's rules allow only Galley's), or a
    /// built-in tool known to only read. Everything else, a tool nobody has seen yet included, is not.
    /// </summary>
    public static bool OnlyReads(string? kind, string toolName) =>
        kind is "mcpToolCall" or "function" || (kind is not null && ReadingKinds.Contains(kind) && !Changes(toolName));
}

/// <summary>
/// The run's shell permissions, written to <c>.cursor/cli.json</c> in the worktree for the time of the run
/// and removed afterwards (before Galley commits), so they never end up in the pull request. A file the
/// project already had is restored as it was.
/// </summary>
internal sealed class PermissionsFile : IDisposable
{
    /// <summary>
    /// Next to Galley's file, for as long as it is there: what the project had in its place (or that it had
    /// nothing), and which process put Galley's file there. A run that is killed cannot put the original back; the
    /// next run in the directory finds this and does it first, so Galley's rules are never taken for the project's own.
    /// </summary>
    internal const string KeptSuffix = ".galley-original";

    private sealed record Kept(int ProcessId, DateTime ProcessStartedUtc, bool Existed, string? Content, bool CreatedDirectory);

    /// <summary>Files this process has in place right now.</summary>
    private static readonly HashSet<string> Held = new(StringComparer.OrdinalIgnoreCase);

    private readonly string _path;
    private readonly string? _original;
    private readonly bool _createdDirectory;

    private PermissionsFile(string path, string? original, bool createdDirectory)
    {
        _path = path;
        _original = original;
        _createdDirectory = createdDirectory;
    }

    public static PermissionsFile Write(string workingDirectory, IReadOnlyList<string> allow, IReadOnlyList<string>? deny = null) =>
        Put(workingDirectory, "cli.json", original =>
            JsonSerializer.Serialize(new { permissions = new { allow, deny = (IReadOnlyList<string>)[.. deny ?? [], .. DenyRules(original)] } }));

    /// <summary>Puts a file into the directory's <c>.cursor</c> folder for the time of the run; what was there comes back afterwards.</summary>
    /// <exception cref="InvalidOperationException">Another session of Galley has its file there right now.</exception>
    public static PermissionsFile Put(string workingDirectory, string name, Func<string?, string> content)
    {
        var directory = Path.Combine(workingDirectory, ".cursor");
        var createdDirectory = !Directory.Exists(directory);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        var kept = path + KeptSuffix;
        lock (Held)
        {
            if (File.Exists(kept))
            {
                var left = ReadKept(kept);
                if (left is not null && IsAlive(left, path))
                {
                    throw new InvalidOperationException(
                        $"another Cursor session started by Galley is working in this directory (process {left.ProcessId}); two cannot share its rules file. Wait for it to end.");
                }

                // A run that was killed left its file here: what the project had comes back before anything else.
                if (left is { Existed: true })
                {
                    File.WriteAllText(path, left.Content ?? "");
                }
                else if (left is not null)
                {
                    File.Delete(path);
                }

                File.Delete(kept);
                createdDirectory |= left?.CreatedDirectory == true;
            }

            var original = File.Exists(path) ? File.ReadAllText(path) : null;
            using var me = Process.GetCurrentProcess();
            File.WriteAllText(kept, JsonSerializer.Serialize(new Kept(me.Id, me.StartTime.ToUniversalTime(), original is not null, original, createdDirectory)));
            File.WriteAllText(path, content(original));
            Held.Add(path);
            return new PermissionsFile(path, original, createdDirectory);
        }
    }

    private static Kept? ReadKept(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Kept>(File.ReadAllText(file));
        }
        catch (JsonException)
        {
            return null; // not written whole: nothing to restore from
        }
    }

    /// <summary>The process that put the file there still runs (the same process, not another one with its number).</summary>
    private static bool IsAlive(Kept kept, string path)
    {
        if (kept.ProcessId == Environment.ProcessId)
        {
            return Held.Contains(path);
        }

        try
        {
            using var owner = Process.GetProcessById(kept.ProcessId);
            return !owner.HasExited && Math.Abs((owner.StartTime.ToUniversalTime() - kept.ProcessStartedUtc).TotalSeconds) < 2;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // no such process, or one that is not ours to look at
        }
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
        lock (Held)
        {
            Held.Remove(_path);
            try
            {
                if (_original is not null)
                {
                    File.WriteAllText(_path, _original);
                    File.Delete(_path + KeptSuffix);
                    return;
                }

                File.Delete(_path);
                File.Delete(_path + KeptSuffix);
                var directory = Path.GetDirectoryName(_path)!;
                if (_createdDirectory && !Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Best effort. What could not be put back stays noted next to the file, and the next run here puts it back.
            }
        }
    }
}
