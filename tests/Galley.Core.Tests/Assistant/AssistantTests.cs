using Galley.Agents.ClaudeCode;
using Galley.Core.Agents;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Assistant;

public sealed class AssistantTests
{
    private static void Apply(AssistantProjection projection, params RunEvent[] events)
    {
        var seq = 0;
        foreach (var e in events)
        {
            projection.Apply(new StoredEvent(++seq, e));
        }
    }

    [Fact]
    public void A_conversation_keeps_messages_requests_decisions_and_the_session_to_continue()
    {
        var projection = new AssistantProjection();
        Apply(projection,
            new AssistantMessage { RunId = "chat-1", Role = "owner", Text = "What needs me?" },
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "T-001.", SessionId = "s-1", Agent = "claude-code" },
            new AssistantRequested { RunId = "chat-1", RequestId = "req-1", Action = AssistantAction.StartRun, Summary = "Start T-001" },
            new AssistantMessage { RunId = "chat-1", Role = "owner", Text = "And T-002?" });

        var conversation = projection.Find("chat-1")!;
        Assert.True(conversation.IsWaiting);
        Assert.Equal("s-1", conversation.SessionFor("claude-code"));
        Assert.Null(conversation.SessionFor("cursor"));
        Assert.True(Assert.Single(conversation.Requests).IsPending);

        Apply(projection, new AssistantRequestDecided { RunId = "chat-1", RequestId = "req-1", Approved = true, DecidedBy = "desktop", Outcome = "Started T-001." });
        Assert.Equal("Started T-001.", projection.Request("req-1")!.Decision!.Outcome);
        Assert.Same(conversation, projection.Latest);
    }

    [Fact]
    public void A_ticket_is_started_for_the_assistant_only_so_often_and_voice_approves_only_what_is_named()
    {
        var config = new GalleyConfig { Delegate = new DelegateSettings { StartRun = true } };
        var now = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        AssistantRequestState Started(string id, string ticket, string by, double hoursAgo) => new(
            new AssistantRequested { RunId = "chat", RequestId = id, Action = AssistantAction.StartRun, Project = @"C:\repo", TicketId = ticket, Summary = "start" },
            new AssistantRequestDecided { RunId = "chat", RequestId = id, Approved = true, DecidedBy = by, OccurredAt = now.AddHours(-hoursAgo) });
        AssistantRequestState[] requests =
        [
            Started("1", "T-1", "delegated", 30), // too long ago
            Started("2", "T-1", "delegated", 3),
            Started("3", "T-1", "desktop", 2), // the owner's own approval does not count
            Started("4", "T-2", "delegated", 2), // another ticket
            Started("5", "T-1", "delegated", 1),
        ];

        Assert.Equal(2, Delegation.DelegatedStarts(requests, @"C:\repo", "T-1", now));
        Assert.Equal(1, Delegation.DelegatedStarts(requests, @"C:\repo", "T-2", now));
        Assert.True(Delegation.ActsAlone(config, AssistantAction.StartRun, delegatedStarts: 1));
        Assert.False(Delegation.ActsAlone(config, AssistantAction.StartRun, delegatedStarts: 2)); // a failing ticket is not restarted for ever

        Assert.True(Delegation.ByVoice(AssistantAction.StartRun));
        Assert.False(Delegation.ByVoice(AssistantAction.SaveProjectMap)); // what agents are told: read it, then click
        Assert.False(Delegation.ByVoice(AssistantAction.Merge));
    }

    [Fact]
    public void Only_what_the_owner_delegated_is_done_alone_and_a_send_back_only_below_the_round_cap()
    {
        var nothing = new GalleyConfig();
        Assert.False(Delegation.ActsAlone(nothing, AssistantAction.StartRun));
        Assert.StartsWith("The owner delegated nothing", Delegation.Describe(nothing));

        var some = new GalleyConfig { Delegate = new DelegateSettings { StartRun = true, SendBack = true } };
        Assert.True(Delegation.ActsAlone(some, AssistantAction.StartRun));
        Assert.False(Delegation.ActsAlone(some, AssistantAction.OpenPullRequest));
        Assert.False(Delegation.ActsAlone(some, AssistantAction.StartRetro)); // cannot be delegated at all
        Assert.False(Delegation.ActsAlone(some, AssistantAction.SaveProjectMap));
        Assert.False(Delegation.ActsAlone(new GalleyConfig { Delegate = new DelegateSettings { DraftTicket = true, StartRun = true, StopRun = true, SendBack = true, OpenPr = true, Merge = true } },
            AssistantAction.SetProjectCommands)); // commands run on the owner's machine: never without a click
        Assert.False(Delegation.ByVoice(AssistantAction.SetProjectCommands));
        Assert.Contains("the project's setup and check commands", Delegation.Describe(some));

        // No round limit set: the Assistant sends back on its own into rounds 2 and 3, then it is the owner's again.
        Assert.True(Delegation.ActsAlone(some, AssistantAction.SendBack, round: 2));
        Assert.False(Delegation.ActsAlone(some, AssistantAction.SendBack, round: 3));
        Assert.True(Delegation.ActsAlone(some with { RoundLimit = 5 }, AssistantAction.SendBack, round: 4));
        Assert.False(Delegation.ActsAlone(some with { RoundLimit = 2 }, AssistantAction.SendBack, round: 2));
        Assert.Contains("Never yours: dropping, permissions, limits.", Delegation.Describe(some));

        // Merging has a switch of its own, off like the rest; what may be merged is MergeGate's business.
        Assert.False(Delegation.ActsAlone(some, AssistantAction.Merge));
        Assert.True(Delegation.ActsAlone(some with { Delegate = some.Delegate with { Merge = true } }, AssistantAction.Merge));
        Assert.Contains("A merge you ask for is refused, delegated or not, unless", Delegation.Describe(some));
    }

    [Fact]
    public void Work_that_nothing_checked_is_merged_on_a_clean_review_only_when_the_owner_switched_that_on()
    {
        static PlanItem Reviewed(CheckFinished? check = null, IntentStatus intent = IntentStatus.Met) => new()
        {
            TicketId = "T-1", Title = "Docs", State = TicketState.InReview, PullRequestNumber = 5,
            LatestRun = new RunSummary
            {
                RunId = "r", TicketId = "T-1", TicketTitle = "Docs", Agent = "claude-code", WorkingDirectory = "/p", StartedAt = DateTimeOffset.UtcNow, Status = RunStatus.Completed, Check = check,
                Review = new ReviewFinished { RunId = "r", Agent = "claude-code", Model = "claude-fable-5-2", Intent = [new IntentVerdict { Line = "done", Status = intent }] },
            },
        };
        var open = Galley.Core.Git.PullRequestStatus.FromJson("""{"state":"OPEN","mergeable":"MERGEABLE","mergeStateStatus":"CLEAN"}""");

        Assert.Contains("nothing checked this work", Galley.Core.Review.MergeGate.Refusal(Reviewed(), open, [])!.Reason);
        Assert.Null(Galley.Core.Review.MergeGate.Refusal(Reviewed(), open, [], allowUnchecked: true));

        // The switch lets nothing else through: an unmet intent line and a check that ran and failed are refused as before.
        Assert.NotNull(Galley.Core.Review.MergeGate.Refusal(Reviewed(intent: IntentStatus.Partly), open, [], allowUnchecked: true));
        var failed = new CheckFinished { RunId = "r", Command = "dotnet test", Passed = false, ExitCode = 1 };
        Assert.Contains("failed", Galley.Core.Review.MergeGate.Refusal(Reviewed(failed), open, [], allowUnchecked: true)!.Reason);
    }

    [Fact]
    public void An_answer_costs_what_its_session_added_not_what_the_session_cost_so_far()
    {
        var projection = new AssistantProjection();
        Apply(projection,
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "One", SessionId = "s-1", Agent = "claude-code", CostUsd = 0.20m },
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "Two", SessionId = "s-1", Agent = "claude-code", CostUsd = 0.45m },
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "Three", SessionId = "s-2", Agent = "claude-code", CostUsd = 0.10m }, // a new session starts from nothing
            new AssistantMessage { RunId = "chat-2", Role = "assistant", Text = "Other", SessionId = "s-9", Agent = "claude-code", CostUsd = 0.30m });

        Assert.Equal([0.20m, 0.25m, 0.10m], projection.Find("chat-1")!.Messages.Select(m => m.CostUsd!.Value));
        Assert.Equal(0.30m, projection.Find("chat-2")!.Messages.Single().CostUsd);
    }

    [Fact]
    public void A_wake_by_galley_waits_for_an_answer_and_is_not_the_owners_latest_conversation()
    {
        var projection = new AssistantProjection();
        Apply(projection,
            new AssistantMessage { RunId = "chat-1", Role = "owner", Text = "Status?" },
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "Fine.", SessionId = "s-1", Agent = "claude-code" },
            new AssistantMessage { RunId = "manager-20261127-api", Role = "galley", Text = "T-1 needs a decision", WokenFor = ["r1", "r2"] });

        Assert.True(projection.Find("manager-20261127-api")!.IsWaiting);
        Assert.Equal("chat-1", projection.Latest!.Id);
        Assert.Equal("manager-20261127-api", projection.LatestManager!.Id);
        Assert.Equal(["r1", "r2"], projection.WokenFor.Order());
        Assert.Equal("manager-20261127-my-api", Delegation.ManagerConversationId("My API", new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero).ToLocalTime()));
    }

    [Fact]
    public void A_failed_answer_is_not_a_session_to_continue()
    {
        var projection = new AssistantProjection();
        Apply(projection,
            new AssistantMessage { RunId = "chat-1", Role = "assistant", Text = "", SessionId = "s-1", Agent = "claude-code", Error = "boom" });

        Assert.Null(projection.Find("chat-1")!.SessionFor("claude-code"));
    }

    [Fact]
    public async Task A_drafted_ticket_gets_the_next_id_and_parses_back()
    {
        var project = Directory.CreateTempSubdirectory("galley-assist").FullName;
        Directory.CreateDirectory(TicketStore.Directory(project));
        await File.WriteAllTextAsync(Path.Combine(TicketStore.Directory(project), "T-007.md"), "x");

        var id = await TicketWriter.WriteAsync(project, "Stop tracking \"pycache\"", ["git ls-files shows no .pyc", "pytest passes"], "Remove cached files.");

        Assert.Equal("T-008", id);
        var ticket = TicketParser.Parse(await File.ReadAllTextAsync(Path.Combine(TicketStore.Directory(project), "T-008.md")));
        Assert.Equal(("T-008", "Stop tracking 'pycache'"), (ticket.Id, ticket.Title));
        Assert.Equal(["git ls-files shows no .pyc", "pytest passes"], ticket.Intent);
        Assert.Contains("Remove cached files.", ticket.Body);

        await Assert.ThrowsAsync<InvalidOperationException>(() => TicketWriter.WriteAsync(project, "Again", [], null, "T-008"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => TicketWriter.WriteAsync(project, "Escape", [], null, "../evil"));
    }

    [Fact]
    public async Task The_state_names_projects_and_tells_what_needs_the_owner()
    {
        var dir = Directory.CreateTempSubdirectory("galley-assist").FullName;
        var project = Path.Combine(dir, "calc");
        Directory.CreateDirectory(project);
        await TicketWriter.WriteAsync(project, "Add sub", ["sub works"], null, "T-001");
        var configPath = Path.Combine(dir, "projects.json");
        await new GalleyConfig { DailyBudgetUsd = 5m }.WithProject(new ProjectConfig { Path = project }).SaveAsync(configPath);
        var log = new MemoryLog(
            new RunStarted { RunId = "r1", TicketId = "T-001", TicketTitle = "Add sub", Agent = "claude-code", Model = "haiku", WorkingDirectory = project },
            new UsageReported { RunId = "r1", CostUsd = 0.02m },
            new RunFinished { RunId = "r1", Outcome = RunOutcome.Completed },
            new ActionFailed { RunId = "action-1", ProjectPath = project, TicketId = "T-001", Error = "gh pr merge failed:" + Environment.NewLine + "the base branch policy prohibits the merge." },
            new ActionFailed { RunId = "action-0", TicketId = "T-009", Error = "an old one", OccurredAt = DateTimeOffset.UtcNow.AddDays(-3) });

        var state = await GalleyState.LoadAsync(log, configPath, _ => true);

        Assert.Same(state.Projects[0], state.FindProject("CALC"));
        Assert.Same(state.Projects[0], state.FindProject(null)); // one project: that one
        Assert.Null(state.FindProject("nope"));
        var overview = state.Overview(DateTimeOffset.Now);
        Assert.Contains("of the $5.00 daily budget", overview);
        Assert.Contains("T-001 Add sub — needs the owner", overview);
        Assert.Contains("T-001 (calc): gh pr merge failed: the base branch policy prohibits the merge.", overview); // what the owner saw fail in the app
        Assert.DoesNotContain("an old one", overview);
        Assert.Contains("Run r1 (round 1, claude-code haiku): completed, $0.020", state.TicketText(state.Projects[0], "t-001"));
        Assert.Equal("Nothing is running.", state.RunningText());
    }

    [Fact]
    public void The_assistant_gets_only_galleys_tools_and_continues_its_session()
    {
        var dir = Directory.CreateTempSubdirectory("galley-assist").FullName;
        var config = Path.Combine(dir, "mcp.json");
        File.WriteAllText(config, """{"mcpServers":{"galley":{"command":"galley","args":["mcp"]}}}""");
        var adapter = new ClaudeCodeAdapter(new ClaudeCodeOptions { AllowedTools = ["Bash(python:*)"] });

        var args = adapter.BuildStartInfo(new AgentRunRequest { RunId = "chat-1", Prompt = "hi", WorkingDirectory = dir, McpConfigPath = config, ResumeSessionId = "s-1" }, Guid.Empty)
            .ArgumentList.ToList();

        Assert.Equal("s-1", args[args.IndexOf("--resume") + 1]);
        Assert.DoesNotContain("--session-id", args);
        Assert.Equal("dontAsk", args[args.IndexOf("--permission-mode") + 1]);
        Assert.Equal(config, args[args.IndexOf("--mcp-config") + 1]);
        Assert.Contains("--strict-mcp-config", args);
        Assert.Equal("", args[args.IndexOf("--tools") + 1]);
        Assert.Equal(["--allowedTools", "mcp__galley"], args[^2..]);
        Assert.DoesNotContain("Bash(python:*)", args);
    }

    private sealed class MemoryLog(params RunEvent[] events) : IEventLog
    {
        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<StoredEvent>();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            events.Select((e, i) => new StoredEvent(i + 1, e)).ToAsyncEnumerable();
    }
}
