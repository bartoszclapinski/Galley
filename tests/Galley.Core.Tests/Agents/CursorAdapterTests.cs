using Galley.Agents.Cursor;
using Galley.Core.Agents;
using Galley.Core.Events;

namespace Galley.Core.Tests.Agents;

/// <summary>Lines recorded from Cursor CLI 2026.11.19 (agent -p --output-format stream-json), shortened.</summary>
public sealed class CursorStreamTranslatorTests
{
    private const string Init = """{"type":"system","subtype":"init","apiKeySource":"login","cwd":"C:\\w","session_id":"f828","model":"Composer 2.5","permissionMode":"default"}""";
    private const string Thinking = """{"type":"thinking","subtype":"delta","text":"The user wants","session_id":"f828"}""";
    private const string Assistant = """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Checking `calc.py` and adding `sub(a, b)`.\n"}]},"session_id":"f828"}""";
    private const string ReadStarted = """{"type":"tool_call","subtype":"started","call_id":"call-1","tool_call":{"readToolCall":{"args":{"path":"C:\\w\\calc.py"}}},"session_id":"f828"}""";
    private const string ReadCompleted = """{"type":"tool_call","subtype":"completed","call_id":"call-1","tool_call":{"readToolCall":{"args":{"path":"C:\\w\\calc.py"},"result":{"success":{"content":"def add(a, b):\n    return a + b\n","totalLines":2}}}},"session_id":"f828"}""";
    private const string ShellRejected = """{"type":"tool_call","subtype":"completed","call_id":"call-2","tool_call":{"shellToolCall":{"args":{"command":"git log --oneline","workingDirectory":"C:\\w"},"result":{"rejected":{"command":"git log --oneline","workingDirectory":"C:\\w","reason":"","isReadonly":false}}}},"session_id":"f828"}""";
    private const string Result = """{"type":"result","subtype":"success","duration_ms":8598,"duration_api_ms":8598,"is_error":false,"result":"Added sub.","session_id":"f828","request_id":"r","usage":{"inputTokens":8925,"outputTokens":1545,"cacheReadTokens":83648,"cacheWriteTokens":0}}""";

    private readonly CursorStreamTranslator _translator = new("run-1");

    [Fact]
    public void A_recorded_run_becomes_session_message_tools_usage_and_finish()
    {
        var events = new[] { Init, Thinking, Assistant, ReadStarted, ReadCompleted, ShellRejected, Result }
            .SelectMany(_translator.Translate).ToList();

        Assert.Collection(events,
            e => Assert.Equal(("f828", "Composer 2.5"), (Assert.IsType<AgentSessionStarted>(e).SessionId, ((AgentSessionStarted)e).Model)),
            e => Assert.Equal("Checking `calc.py` and adding `sub(a, b)`.", Assert.IsType<AgentMessage>(e).Text),
            e =>
            {
                var call = Assert.IsType<ToolCall>(e);
                Assert.Equal(("call-1", "Read"), (call.ToolCallId, call.ToolName));
                Assert.Equal("calc.py", ToolInput.Describe(call.InputJson));
            },
            e => Assert.Contains("def add", Assert.IsType<ToolResult>(e).Output),
            e =>
            {
                var rejected = Assert.IsType<ToolResult>(e);
                Assert.True(rejected.IsError);
                Assert.Equal("Not allowed: git log --oneline", rejected.Output);
            },
            e =>
            {
                var usage = Assert.IsType<UsageReported>(e);
                Assert.Equal((8925L, 1545L, 83648L), (usage.InputTokens, usage.OutputTokens, usage.CacheReadTokens));
                Assert.Null(usage.CostUsd);
                Assert.Equal(8598, usage.DurationMs);
            },
            e => Assert.Equal((RunOutcome.Completed, "Added sub."), (Assert.IsType<RunFinished>(e).Outcome, ((RunFinished)e).Summary)));
        Assert.True(_translator.SawResult);
    }

    [Fact]
    public void An_error_result_fails_the_run_and_junk_is_ignored()
    {
        Assert.Empty(_translator.Translate("not json"));
        var finished = _translator.Translate("""{"type":"result","subtype":"error","is_error":true}""").OfType<RunFinished>().Single();
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
    }
}

public sealed class CursorAdapterTests
{
    private static AgentRunRequest Request(string dir) => new() { RunId = "r1", Prompt = "Do it.", WorkingDirectory = dir };

    [Fact]
    public void Shell_rules_are_translated_and_other_tools_need_none()
    {
        Assert.Equal(["Shell(python)", "Shell(dotnet test)", "Shell(npm)"],
            CursorAdapter.CursorPermissions(["Read", "Bash(python:*)", "Bash(dotnet test:*)", "Edit", "Bash(npm)", "Bash(python:*)"]));
    }

    [Fact]
    public void The_command_line_uses_stdin_for_the_prompt_never_force_and_ask_mode_for_read_only()
    {
        var adapter = new CursorAdapter(new CursorOptions());
        var command = new CursorCommand("node.exe", ["index.js"]);

        var args = adapter.BuildStartInfo(Request(@"C:\w") with { Model = "composer-2.5", ReadOnly = true }, command).ArgumentList.ToList();

        Assert.Equal(["index.js", "-p", "--output-format", "stream-json", "--trust", "--workspace", @"C:\w", "--model", "composer-2.5", "--mode", "ask"], args);
        Assert.DoesNotContain("--force", args);
        Assert.DoesNotContain("--yolo", args);
        Assert.DoesNotContain("Do it.", args);
    }

    [Fact]
    public void The_assistant_on_cursor_gets_galleys_tools_and_reading_and_is_forbidden_to_write_or_run()
    {
        var adapter = new CursorAdapter(new CursorOptions());
        var request = Request(@"C:\w") with { McpConfigPath = @"C:\w\mcp.json", ReadableDirectories = [@"C:\ppi", @"C:\p\web"], ResumeSessionId = "s-1" };

        var args = adapter.BuildStartInfo(request, new CursorCommand("agent", [])).ArgumentList.ToList();
        Assert.Equal(
            ["-p", "--output-format", "stream-json", "--trust", "--workspace", @"C:\w", "--approve-mcps", "--add-dir", @"C:\ppi", "--add-dir", @"C:\p\web", "--resume", "s-1"],
            args);
        Assert.DoesNotContain("--mode", args); // ask mode would refuse Galley's request tools too

        // The rules: every write and shell command refused, the MCP servers of the config allowed.
        Assert.Equal(["Mcp(galley:*)"], AssistantRules.Allow("""{"mcpServers":{"galley":{"command":"galley","args":["mcp"]}}}"""));
        Assert.Empty(AssistantRules.Allow("not json"));
        var dir = Directory.CreateTempSubdirectory("galley-cursor").FullName;
        using (PermissionsFile.Write(dir, ["Mcp(galley:*)"], AssistantRules.Deny))
        using (PermissionsFile.Put(dir, "mcp.json", _ => "{}"))
        {
            var rules = File.ReadAllText(Path.Combine(dir, ".cursor", "cli.json"));
            Assert.Contains("\"allow\":[\"Mcp(galley:*)\"]", rules);
            Assert.Contains("\"deny\":[\"Write(**)\",\"Shell(*)\",\"Shell(**)\"]", rules);
            Assert.True(File.Exists(Path.Combine(dir, ".cursor", "mcp.json")));
        }

        Assert.False(Directory.Exists(Path.Combine(dir, ".cursor")));

        // The watch: tools that change things are known, and the projects count as inside for reading.
        Assert.True(AssistantRules.Changes("Shell"));
        Assert.True(AssistantRules.Changes("Edit"));
        Assert.False(AssistantRules.Changes("Read"));
        Assert.False(AssistantRules.Changes("propose_plan"));
        var read = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = @"C:\ppi\main.go" });
        var elsewhere = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = @"C:\ppix\main.go" });
        Assert.Empty(Workspace.PathsOutside(read, @"C:\w", alsoInside: [@"C:\ppi"]));
        Assert.Single(Workspace.PathsOutside(elsewhere, @"C:\w", alsoInside: [@"C:\ppi"]));
        Assert.Single(Workspace.PathsOutside(read, @"C:\w"));

        var prompt = CursorAdapter.BuildPrompt(request);
        Assert.Contains(@"only these directories: C:\ppi, C:\p\web", prompt);
        Assert.DoesNotContain("Work only inside the current directory", prompt);
    }

    [Fact]
    public void The_prompt_tells_the_agent_to_stay_in_the_worktree_and_carries_the_answer_schema()
    {
        var prompt = CursorAdapter.BuildPrompt(Request(@"C:\w") with { OutputSchema = """{"type":"object"}""" });

        Assert.StartsWith("Do it.", prompt);
        Assert.Contains(@"Work only inside the current directory (C:\w)", prompt);
        Assert.Contains("take precedence over any personal or editor rules", prompt);
        Assert.EndsWith("""{"type":"object"}""", prompt);
    }

    [Fact]
    public void Paths_outside_the_worktree_are_found_in_tool_arguments()
    {
        var root = Path.Combine(Path.GetTempPath(), "galley-ws", "run");
        var sibling = Path.Combine(Path.GetTempPath(), "galley-ws", "run-other", "x.py");
        string Args(string key, string value) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { [key] = value });

        Assert.Empty(Workspace.PathsOutside(Args("path", Path.Combine(root, "calc.py")), root));
        Assert.Empty(Workspace.PathsOutside(Args("path", "src/calc.py"), root));
        Assert.Empty(Workspace.PathsOutside(Args("workingDirectory", root), root));
        Assert.Equal([sibling], Workspace.PathsOutside(Args("path", sibling), root)); // a prefix is not inside
        Assert.Single(Workspace.PathsOutside(Args("targetDirectory", Path.GetTempPath()), root));
        Assert.Single(Workspace.PathsOutside(Args("path", "../secret.txt"), root));
        Assert.Empty(Workspace.PathsOutside("""{"command":"python -m pytest"}""", root));
    }

    [Fact]
    public void Cursors_own_notes_about_the_workspace_are_not_outside()
    {
        var home = Path.Combine(Path.GetTempPath(), "home");
        var workspace = Path.Combine(Path.GetTempPath(), "wt", "T-1");
        var notes = Workspace.CursorProjectDirectory(workspace, home);
        string Args(string path) => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = path });

        Assert.Empty(Workspace.PathsOutside(Args(Path.Combine(notes, "agent-transcripts")), workspace, home));
        Assert.Single(Workspace.PathsOutside(Args(Path.Combine(home, ".cursor", "projects", "other")), workspace, home));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(Path.Combine(home, ".cursor", "projects", "C-a-b"), Workspace.CursorProjectDirectory(@"C:\a\b", home));
            Assert.Equal(Path.Combine(home, ".cursor", "projects", "C-Temp-galley-cursorax21ndu5-juh"),
                Workspace.CursorProjectDirectory(@"C:\Temp\galley-cursorax21ndu5.juh", home));
        }
    }

    [Fact]
    public void The_permissions_file_lives_only_for_the_run_and_an_existing_one_is_restored()
    {
        var dir = Directory.CreateTempSubdirectory("galley-cursor").FullName;
        using (PermissionsFile.Write(dir, ["Shell(python)"]))
        {
            Assert.Contains("Shell(python)", File.ReadAllText(Path.Combine(dir, ".cursor", "cli.json")));
        }

        Assert.False(Directory.Exists(Path.Combine(dir, ".cursor")));

        Directory.CreateDirectory(Path.Combine(dir, ".cursor"));
        File.WriteAllText(Path.Combine(dir, ".cursor", "cli.json"), "{\"mine\":true}");
        using (PermissionsFile.Write(dir, []))
        {
        }

        Assert.Equal("{\"mine\":true}", File.ReadAllText(Path.Combine(dir, ".cursor", "cli.json")));
    }

    [Fact]
    public void What_the_project_itself_forbids_stays_forbidden_during_a_run()
    {
        var dir = Directory.CreateTempSubdirectory("galley-cursor").FullName;
        Directory.CreateDirectory(Path.Combine(dir, ".cursor"));
        const string own = """{"permissions":{"allow":["Shell(ls)"],"deny":["Shell(rm)","Read(.env)"]}}""";
        File.WriteAllText(Path.Combine(dir, ".cursor", "cli.json"), own);

        using (PermissionsFile.Write(dir, ["Shell(python)"]))
        {
            var during = File.ReadAllText(Path.Combine(dir, ".cursor", "cli.json"));
            Assert.Contains("Shell(python)", during);
            Assert.DoesNotContain("Shell(ls)", during); // the run's allow list is Galley's
            Assert.Contains("Shell(rm)", during);
            Assert.Contains("Read(.env)", during);
        }

        Assert.Equal(own, File.ReadAllText(Path.Combine(dir, ".cursor", "cli.json")));
    }

    [Fact]
    public void The_newest_installed_version_is_used()
    {
        var install = Directory.CreateTempSubdirectory("galley-cursor-cli").FullName;
        foreach (var name in (string[])["2026.9.3-aaa111", "2026.11.19-f005e9d", "2026.11.19-f005e9d.previous", "2026.11.2-bbb222"])
        {
            Directory.CreateDirectory(Path.Combine(install, "versions", name));
        }

        Assert.Equal("2026.11.19-f005e9d", Path.GetFileName(CursorCli.NewestVersion(install)));
    }

    [Fact]
    public async Task A_missing_cli_fails_the_run_instead_of_throwing()
    {
        var dir = Directory.CreateTempSubdirectory("galley-cursor").FullName;
        var adapter = new CursorAdapter(new CursorOptions { ExecutablePath = "galley-no-such-cursor-agent" });

        var finished = Assert.IsType<RunFinished>(Assert.Single(await adapter.RunAsync(Request(dir)).ToListAsync()));

        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("Could not start", finished.Error);
        Assert.False(Directory.Exists(Path.Combine(dir, ".cursor"))); // the permissions file is gone again
    }
}
