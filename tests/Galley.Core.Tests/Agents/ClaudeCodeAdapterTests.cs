using Galley.Agents.ClaudeCode;
using Galley.Core.Agents;
using Galley.Core.Events;

namespace Galley.Core.Tests.Agents;

public sealed class ClaudeCodeAdapterTests
{
    [Fact]
    public async Task Missing_executable_finishes_the_run_as_failed_instead_of_throwing()
    {
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions { ExecutablePath = "galley-no-such-claude-executable" });

        var events = await adapter.RunAsync(Request(Path.GetTempPath())).ToListAsync();

        var finished = Assert.IsType<RunFinished>(Assert.Single(events));
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("Could not start", finished.Error);
    }

    [Fact]
    public void A_read_only_run_gets_only_reading_tools_and_the_answer_schema()
    {
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions { AllowedTools = ["Read", "Edit", "Bash(python:*)"] });

        var args = adapter.BuildStartInfo(Request(".") with { ReadOnly = true, OutputSchema = "{\"type\":\"object\"}" }, Guid.Empty).ArgumentList.ToList();

        Assert.Equal("dontAsk", args[args.IndexOf("--permission-mode") + 1]);
        Assert.Equal("Read,Grep,Glob", args[args.IndexOf("--tools") + 1]);
        Assert.Equal("{\"type\":\"object\"}", args[args.IndexOf("--json-schema") + 1]);
        Assert.DoesNotContain("--allowedTools", args);
        Assert.DoesNotContain("Edit", args);
    }

    [Fact]
    public void Session_records_of_a_directory_are_found_where_the_tools_keep_them()
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // the examples are Windows paths
        }

        Assert.Equal(@"C:\Users\me\.claude\projects\F--Dev-galley-worktrees-api-T-001-20261122-101500-ab12",
            ClaudeCodeAdapter.SessionRecords(@"F:\Dev\galley\worktrees\api\T-001-20261122-101500-ab12\", @"C:\Users\me\.claude"));
        Assert.Equal(@"C:\Users\me\.cursor\projects\F-Dev-galley-worktrees-api-T-001-20261122-101500-ab12",
            Galley.Agents.Cursor.CursorCli.SessionRecords(@"F:\Dev\galley\worktrees\api\T-001-20261122-101500-ab12", @"C:\Users\me"));
    }

    [Fact]
    public void The_assistant_gets_galleys_tools_and_may_read_the_projects_but_nothing_else()
    {
        var dir = Directory.CreateTempSubdirectory("galley-mcp").FullName;
        var config = Path.Combine(dir, "mcp.json");
        File.WriteAllText(config, """{"mcpServers":{"galley":{"command":"galley","args":["mcp"]}}}""");
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions { AllowedTools = ["Edit", "Bash(python:*)"] });

        var without = adapter.BuildStartInfo(Request(dir) with { McpConfigPath = config }, Guid.Empty).ArgumentList.ToList();
        var with = adapter.BuildStartInfo(Request(dir) with { McpConfigPath = config, ReadableDirectories = [@"F:\Repos\One", @"F:\Repos\Two"] }, Guid.Empty).ArgumentList.ToList();

        Assert.Equal("", without[without.IndexOf("--tools") + 1]); // no project to look at: Galley's tools only
        Assert.DoesNotContain("--add-dir", without);

        Assert.Equal("Read,Grep,Glob", with[with.IndexOf("--tools") + 1]); // reading and searching exist; editing and the shell do not
        Assert.Equal([@"F:\Repos\One", @"F:\Repos\Two"], with.Skip(with.IndexOf("--add-dir") + 1).Take(2));
        Assert.StartsWith("--", with[with.IndexOf("--add-dir") + 3]); // the list of directories ends there
        Assert.Equal("dontAsk", with[with.IndexOf("--permission-mode") + 1]);
        // Reading is let in by the directories, never by name: "Read" among the allowed tools would open every path on the machine.
        Assert.Equal(["--allowedTools", "mcp__galley"], with[^2..]);
        Assert.Equal(1, with.Count(a => a == "Read,Grep,Glob"));
        Assert.DoesNotContain("Read", with);
        Assert.DoesNotContain("Grep", with);
        Assert.DoesNotContain("Glob", with);
        Assert.DoesNotContain("Edit", with);
        Assert.DoesNotContain("Bash(python:*)", with);
    }

    [Fact]
    public void A_normal_run_keeps_its_permission_mode_and_allowed_tools_last()
    {
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions { AllowedTools = ["Read", "Edit"] });

        var args = adapter.BuildStartInfo(Request("."), Guid.Empty).ArgumentList.ToList();

        Assert.Equal("acceptEdits", args[args.IndexOf("--permission-mode") + 1]);
        Assert.DoesNotContain("--tools", args);
        Assert.DoesNotContain("--json-schema", args);
        Assert.Equal(["--allowedTools", "Read", "Edit"], args[^3..]);
    }

    [Fact]
    public void Runs_are_isolated_from_the_owners_personal_setup_unless_turned_off()
    {
        var isolated = new ClaudeCodeAdapter(new ClaudeCodeOptions()).BuildStartInfo(Request("."), Guid.Empty).ArgumentList.ToList();
        Assert.DoesNotContain("--append-system-prompt", isolated);
        var ruled = new ClaudeCodeAdapter(new ClaudeCodeOptions()).BuildStartInfo(Request(".") with { StandingRule = "Answer in English." }, Guid.Empty).ArgumentList.ToList();
        Assert.Equal("Answer in English.", ruled[ruled.IndexOf("--append-system-prompt") + 1]); // said on every call, also when a session is continued

        Assert.Equal("project,local", isolated[isolated.IndexOf("--setting-sources") + 1]); // no user settings: language, plugins, permissions

        // A session that only reads (the reviewer) loads no settings at all: it works in a folder an agent wrote to,
        // and a hook in a settings file there would be run whatever tools the session has.
        var reviewer = new ClaudeCodeAdapter(new ClaudeCodeOptions()).BuildStartInfo(Request(".") with { ReadOnly = true }, Guid.Empty).ArgumentList.ToList();
        Assert.Equal("", reviewer[reviewer.IndexOf("--setting-sources") + 1]);
        Assert.Contains("--strict-mcp-config", isolated); // no user MCP servers, e.g. mail or drive connectors
        Assert.Contains("--disable-slash-commands", isolated); // no personal skills or commands

        var personal = new ClaudeCodeAdapter(new ClaudeCodeOptions { Isolated = false }).BuildStartInfo(Request("."), Guid.Empty).ArgumentList.ToList();
        Assert.DoesNotContain("--setting-sources", personal);
        Assert.DoesNotContain("--strict-mcp-config", personal);
    }

    /// <summary>
    /// Runs the real Claude Code on a throwaway git repo. Costs a few cents, so it only runs
    /// when GALLEY_LIVE_TESTS=1.
    /// </summary>
    [LiveFact]
    public async Task Live_run_edits_a_file_and_reports_cost()
    {
        var directory = Path.Combine(Path.GetTempPath(), "galley-live", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "calc.py"), "def add(a, b):\n    return a + b\n");
        var nativeLog = Path.Combine(directory, "native.ndjson");

        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions());
        var request = Request(directory) with
        {
            Prompt = "In calc.py add a function sub(a, b) that returns a - b. Do not run anything.",
            Model = "haiku",
            MaxBudgetUsd = 0.30m,
            NativeLogPath = nativeLog,
        };

        var events = await adapter.RunAsync(request).ToListAsync();

        Assert.Equal(RunOutcome.Completed, Assert.IsType<RunFinished>(events.Last()).Outcome);
        Assert.Contains(events, e => e is AgentSessionStarted);
        Assert.True(events.OfType<UsageReported>().Single().CostUsd > 0);
        Assert.Contains("def sub", await File.ReadAllTextAsync(Path.Combine(directory, "calc.py")));
        Assert.True(new FileInfo(nativeLog).Length > 0);
    }

    [LiveFact]
    public async Task Live_run_stops_when_cancelled()
    {
        var directory = Path.Combine(Path.GetTempPath(), "galley-live", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        using var stop = new CancellationTokenSource();
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions());
        var request = Request(directory) with
        {
            Prompt = "Write a 2000-word essay about the history of compilers into essay.md.",
            Model = "haiku",
            MaxBudgetUsd = 0.30m,
        };

        var events = new List<RunEvent>();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await foreach (var e in adapter.RunAsync(request, stop.Token))
        {
            events.Add(e);
            if (e is AgentSessionStarted)
            {
                stop.Cancel();
            }
        }

        Assert.Equal(RunOutcome.Stopped, Assert.IsType<RunFinished>(events.Last()).Outcome);
        Assert.Single(events.OfType<RunFinished>()); // the interrupted turn's own ending is not a second outcome
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"stopping took {watch.Elapsed}");
        // A stopped run still says what it cost: it is asked to interrupt before it is killed.
        Assert.NotNull(events.OfType<UsageReported>().Single().CostUsd);
    }

    private static AgentRunRequest Request(string workingDirectory) => new()
    {
        RunId = "r1",
        Prompt = "hello",
        WorkingDirectory = workingDirectory,
    };
}

/// <summary>A test that talks to a real agent; skipped unless GALLEY_LIVE_TESTS=1.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("GALLEY_LIVE_TESTS") != "1")
        {
            Skip = "Live agent test; set GALLEY_LIVE_TESTS=1 to run.";
        }
    }
}
