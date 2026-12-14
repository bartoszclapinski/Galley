using System.Runtime.CompilerServices;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Retro;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Retro;

public sealed class RetroTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    private static RunSummary Run(string id, string ticket, int minutes, Action<RunSummary>? _ = null) => new()
    {
        RunId = id, TicketId = ticket, TicketTitle = "Title " + ticket, Agent = "claude-code", Model = "haiku",
        WorkingDirectory = "/p", RepositoryRoot = "/p", StartedAt = T0.AddMinutes(minutes), FinishedAt = T0.AddMinutes(minutes + 2),
        Status = RunStatus.Completed, CostUsd = 0.01m,
    };

    private static readonly IReadOnlyList<(string, string)> Known = [("r1", "T-1"), ("r2", "T-1"), ("r3", "T-2")];

    [Fact]
    public void The_evidence_tells_rounds_notes_checks_reviews_refusals_and_decisions()
    {
        var r1 = Run("r1", "T-1", 0) with
        {
            ToolErrorCount = 3, ToolErrors = ["Not allowed: git log --oneline"],
            Check = new CheckFinished { RunId = "r1", Command = "pytest", Passed = false, Output = "a\nb\nE assert 2 == 3" },
            Review = new ReviewFinished
            {
                RunId = "r1", Agent = "claude-code", Model = "sonnet",
                Intent = [new IntentVerdict { Line = "sub works", Status = IntentStatus.Partly, Reason = "returns float" }],
                Findings = ["leftover print"],
            },
            Decision = new TicketDecided { RunId = "r1", TicketId = "T-1", Decision = TicketDecision.SentBack, DecidedBy = "desktop", Note = "Return ints" },
        };
        var r2 = Run("r2", "T-1", 10) with { Round = 2, Status = RunStatus.Failed, Error = "Stopped at the time limit (20 min)" };

        var text = RetroEvidence.Build([r1, r2], new Dictionary<string, IReadOnlyList<string>> { ["T-1"] = ["sub works"] });

        Assert.Contains("## Ticket T-1: Title T-1", text);
        Assert.Contains("- sub works", text);
        Assert.Contains("Failed tool calls: 3 (0 refused for lack of permission), e.g.: Not allowed: git log --oneline", text);
        Assert.Contains("Check `pytest`: FAILED", text);
        Assert.Contains("E assert 2 == 3", text);
        Assert.Contains("partly: sub works — returns float", text);
        Assert.Contains("finding: leftover print", text);
        Assert.Contains("SENT BACK for another round (by desktop); note: \"Return ints\"", text);
        Assert.Contains("### Run r2 (round 2)", text);
        Assert.Contains("failed — Stopped at the time limit", text);
    }

    [Fact]
    public void The_lab_review_applies_alone_only_what_cannot_weaken_a_guard()
    {
        RetroProposal P(ProposalLayer layer, string? key = null, string op = "set", int evidence = 2) => new()
        {
            Id = "P1", Title = "t", Layer = layer, Change = "c", Evidence = Enumerable.Range(1, evidence).Select(i => "r" + i).ToList(),
            Setting = key is null ? null : new SettingChange { Key = key, Op = op, Value = "x" },
        };

        Assert.True(LabReview.AppliesAlone(P(ProposalLayer.Instructions)));
        Assert.True(LabReview.AppliesAlone(P(ProposalLayer.Settings, "model")));
        Assert.True(LabReview.AppliesAlone(P(ProposalLayer.Settings, "agent")));

        Assert.False(LabReview.AppliesAlone(P(ProposalLayer.Instructions, evidence: 1))); // one run is not a pattern
        Assert.False(LabReview.AppliesAlone(P(ProposalLayer.Process)));
        foreach (var key in new[] { "allow", "budget_usd", "time_limit_minutes", "review_model", "review_agent", "setup", "check" })
        {
            Assert.False(LabReview.AppliesAlone(P(ProposalLayer.Settings, key)), key);
        }

        Assert.False(LabReview.AppliesAlone(P(ProposalLayer.Settings, "allow", "add")));
    }

    [Fact]
    public void A_lab_review_is_due_when_runs_ended_since_the_last_retro_began()
    {
        var runs = new[] { Run("r1", "T-1", 0), Run("r2", "T-1", 30) };
        RetroSummary Retro(int minutes, bool finished) => new()
        {
            RetroId = "retro-1", ProjectPath = "/p", StartedAt = T0.AddMinutes(minutes),
            Started = new RetroStarted { RunId = "retro-1", ProjectPath = "/p", Agent = "claude-code" },
            Finished = finished ? new RetroFinished { RunId = "retro-1", ProjectPath = "/p", Agent = "claude-code" } : null,
        };

        Assert.True(LabReview.Due(runs, null));
        Assert.True(LabReview.Due(runs, Retro(10, finished: true)));   // r2 ended after it began
        Assert.False(LabReview.Due(runs, Retro(10, finished: false))); // one is running
        Assert.False(LabReview.Due(runs, Retro(40, finished: true)));  // it saw them all
        Assert.False(LabReview.Due([Run("r3", "T-2", 50) with { Status = RunStatus.Running, FinishedAt = null }], null));
    }

    [Fact]
    public void Runs_of_different_agent_profiles_are_compared_before_the_tickets()
    {
        var careful = Run("r1", "T-1", 0) with { Profile = "careful", CostUsd = 2m };
        var quick = Run("r2", "T-2", 10) with { Profile = "quick", Status = RunStatus.Failed, ToolRefusals = 2, CostUsd = 0.5m };
        var again = Run("r3", "T-2", 20) with { Profile = "quick", Round = 2, CostUsd = 0.5m };
        var none = new Dictionary<string, IReadOnlyList<string>>();

        var text = RetroEvidence.Build([careful, quick, again], none);
        Assert.StartsWith("## By agent profile", text);
        Assert.Contains("- careful: 1 runs on 1 tickets; 0 failed, 0 with a failed check, 0 were a later round, 0 sent back, 0 tool calls refused; $2.00 in all, $2.00 a run", text);
        Assert.Contains("- quick: 2 runs on 1 tickets; 1 failed, 0 with a failed check, 1 were a later round, 0 sent back, 2 tool calls refused; $1.00 in all, $0.50 a run", text);
        Assert.Contains("profile: quick; instructions version", text);

        // One way of working for all of them: nothing to compare.
        Assert.DoesNotContain("By agent profile", RetroEvidence.Build([quick, again], none));
        Assert.Contains("By agent profile", RetroRunner.BuildPrompt("x", null));
    }

    [Fact]
    public void Only_finished_runs_after_the_last_retro_are_new_material()
    {
        var runs = new[] { Run("r1", "T-1", 0), Run("r2", "T-1", 30), Run("r3", "T-2", 40) with { Status = RunStatus.Running } };

        Assert.Equal(["r1", "r2"], RetroEvidence.RunsSince(runs, null).Select(r => r.RunId));
        Assert.Equal(["r2"], RetroEvidence.RunsSince(runs, T0.AddMinutes(10)).Select(r => r.RunId));
    }

    [Fact]
    public void The_answer_keeps_known_runs_at_most_three_proposals_and_turns_unusable_settings_into_advice()
    {
        var json = """
            {"causes":[
              {"run":"r1","cause":"environment","note":"git refused"},
              {"run":"nope","cause":"spec_gap","note":"unknown run"},
              {"run":"r3","cause":"made_up","note":"bad cause"}],
             "proposals":[
              {"title":"One command per call","layer":"instructions","cause":"missing_procedure","change":"- Run one command per call.","evidence":["r1","r2","ghost"],"expected_effect":"0 refusals"},
              {"title":"Allow git log","layer":"settings","cause":"environment","change":"allow git log","setting":{"key":"allow","op":"add","value":"Bash(git log:*)"},"evidence":["r1","r3"],"expected_effect":"fewer refusals"},
              {"title":"Bad setting","layer":"settings","cause":"environment","change":"set colour","setting":{"key":"colour","op":"set","value":"red"},"evidence":["r1"],"expected_effect":"?"},
              {"title":"Fourth","layer":"process","cause":"spec_gap","change":"x","evidence":["r1","r2"],"expected_effect":"y"}],
             "summary":"Mostly refusals."}
            """;

        var retro = RetroRunner.Parse("retro-1", "/p", "claude-code", "opus", json, Known);

        Assert.Null(retro.Error);
        var cause = Assert.Single(retro.Causes);
        Assert.Equal(("r1", "T-1", FailureCauseKind.Environment), (cause.RunId, cause.TicketId, cause.Cause));
        Assert.Equal(3, retro.Proposals.Count);
        Assert.Equal(["P1", "P2", "P3"], retro.Proposals.Select(p => p.Id));
        Assert.Equal(["r1", "r2"], retro.Proposals[0].Evidence);
        Assert.Equal((ProposalLayer.Settings, "Bash(git log:*)"), (retro.Proposals[1].Layer, retro.Proposals[1].Setting!.Value));
        Assert.Equal(ProposalLayer.Process, retro.Proposals[2].Layer);
        Assert.Null(retro.Proposals[2].Setting);
        Assert.True(retro.Proposals[2].WeakEvidence);
        Assert.Equal("Mostly refusals.", retro.Summary);
    }

    [Fact]
    public void An_answer_that_is_not_json_is_an_error()
    {
        Assert.NotNull(RetroRunner.Parse("retro-1", "/p", "cursor", null, "I could not decide.", Known).Error);
    }

    [Fact]
    public void Settings_changes_are_applied_one_key_at_a_time()
    {
        var project = new ProjectConfig { Path = "/p", Allow = ["Bash(python:*)"] };

        Assert.Equal(["Bash(python:*)", "Bash(git log:*)"], RetroActions.Apply(project, new SettingChange { Key = "allow", Op = "add", Value = "Bash(git log:*)" }).Project.Allow);
        Assert.Empty(RetroActions.Apply(project, new SettingChange { Key = "allow", Op = "remove", Value = "Bash(python:*)" }).Project.Allow);
        Assert.Equal("dotnet test", RetroActions.Apply(project, new SettingChange { Key = "check", Op = "set", Value = "dotnet test" }).Project.Check);
        Assert.Equal("npm ci", RetroActions.Apply(project, new SettingChange { Key = "setup", Op = "set", Value = "npm ci" }).Project.Setup);
        Assert.Null(RetroActions.Apply(project with { Setup = "npm ci" }, new SettingChange { Key = "setup", Op = "remove", Value = "" }).Project.Setup);
        Assert.Equal(30, RetroActions.Apply(project, new SettingChange { Key = "time_limit_minutes", Op = "set", Value = "30" }).Project.TimeLimitMinutes);
        Assert.Throws<InvalidOperationException>(() => RetroActions.Apply(project, new SettingChange { Key = "time_limit_minutes", Op = "set", Value = "soon" }));
        Assert.Throws<InvalidOperationException>(() => RetroActions.Apply(project, new SettingChange { Key = "model", Op = "add", Value = "x" }));
    }

    [Fact]
    public async Task Accepting_an_instructions_change_writes_the_next_retro_ticket_and_records_the_decision()
    {
        var project = Directory.CreateTempSubdirectory("galley-retro").FullName;
        Directory.CreateDirectory(Path.Combine(project, ".galley", "tickets"));
        await File.WriteAllTextAsync(Path.Combine(project, ".galley", "tickets", "R-004.md"), "x");
        var log = new ListLog();
        var retro = Summary(project);
        var proposal = new RetroProposal
        {
            Id = "P1", Title = "One \"command\" per call", Layer = ProposalLayer.Instructions, Change = "- Run one command per call.",
            Evidence = ["r1", "r2"], ExpectedEffect = "0 refusals",
        };

        var outcome = await new RetroActions(log, Path.Combine(project, "projects.json")).AcceptAsync(retro, proposal);

        Assert.Equal("Created ticket R-005", outcome);
        var ticket = TicketParser.Parse(await File.ReadAllTextAsync(Path.Combine(project, ".galley", "tickets", "R-005.md")));
        Assert.Equal(("R-005", "Instructions: One 'command' per call"), (ticket.Id, ticket.Title));
        Assert.Contains("- Run one command per call.", ticket.Body);
        Assert.Equal(3, ticket.Intent.Count);
        var decided = Assert.IsType<RetroDecided>(Assert.Single(log.Events));
        Assert.Equal(("retro-1", "P1", true, "Created ticket R-005"), (decided.RunId, decided.ProposalId, decided.Accepted, decided.Outcome));
    }

    [Fact]
    public async Task Accepting_a_settings_change_updates_projects_json()
    {
        var dir = Directory.CreateTempSubdirectory("galley-retro").FullName;
        var configPath = Path.Combine(dir, "projects.json");
        await new GalleyConfig().WithProject(new ProjectConfig { Path = dir }).SaveAsync(configPath);
        var proposal = new RetroProposal
        {
            Id = "P2", Title = "Allow git log", Layer = ProposalLayer.Settings, Change = "",
            Setting = new SettingChange { Key = "allow", Op = "add", Value = "Bash(git log:*)" },
        };

        var outcome = await new RetroActions(new ListLog(), configPath).AcceptAsync(Summary(dir), proposal);

        Assert.Equal("allow += Bash(git log:*)", outcome);
        Assert.Equal(["Bash(git log:*)"], (await GalleyConfig.LoadAsync(configPath)).Projects.Single().Allow);
    }

    [Fact]
    public async Task A_model_change_is_taken_back_in_one_move_unless_it_was_changed_again()
    {
        var dir = Directory.CreateTempSubdirectory("galley-retro").FullName;
        var configPath = Path.Combine(dir, "projects.json");
        await new GalleyConfig().WithProject(new ProjectConfig { Path = dir, Model = "claude-sonnet-5-5" }).SaveAsync(configPath);
        var log = new ListLog();
        var actions = new RetroActions(log, configPath);
        var proposal = new RetroProposal
        {
            Id = "P2", Title = "A stronger model", Layer = ProposalLayer.Settings, Change = "", Evidence = ["r1", "r2"],
            Setting = new SettingChange { Key = "model", Op = "set", Value = "claude-opus-5-5" },
        };
        async Task<string?> Model() => (await GalleyConfig.LoadAsync(configPath)).Projects.Single().Model;
        RetroSummary Decided(params string[] undone) => Summary(dir) with
        {
            Decisions = log.Events.OfType<RetroDecided>().ToDictionary(d => d.ProposalId), Undone = undone.ToHashSet(),
        };

        // Accepting writes down what takes it back.
        Assert.Equal("model = claude-opus-5-5 (was claude-sonnet-5-5)", await actions.AcceptAsync(Summary(dir), proposal, decidedBy: "galley"));
        var undo = log.Events.OfType<RetroDecided>().Single().Undo!;
        Assert.Equal(("model", "set", "claude-sonnet-5-5"), (undo.Key, undo.Op, undo.Value));

        // One move back; a second one has nothing to take back.
        await actions.UndoAsync(Decided(), proposal);
        Assert.Equal("claude-sonnet-5-5", await Model());
        Assert.Equal("P2", log.Events.OfType<RetroUndone>().Single().ProposalId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => actions.UndoAsync(Decided("P2"), proposal));

        // Changed again since the retro set it: left alone.
        var config = await GalleyConfig.LoadAsync(configPath);
        await (config with { Projects = [config.Projects.Single() with { Model = "claude-haiku-5-5" }] }).SaveAsync(configPath);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => actions.UndoAsync(Decided(), proposal));
        Assert.Contains("model was changed again since (it is claude-haiku-5-5 now)", refused.Message);
        Assert.Equal("claude-haiku-5-5", await Model());

        // A change that is not the agent or the model has no undo.
        await actions.AcceptAsync(Summary(dir), proposal with { Id = "P3", Setting = new SettingChange { Key = "allow", Op = "add", Value = "Bash(git log:*)" } });
        Assert.Null(log.Events.OfType<RetroDecided>().Single(d => d.ProposalId == "P3").Undo);
    }

    [Fact]
    public async Task A_retro_runs_read_only_with_the_schema_and_records_start_and_result()
    {
        var log = new ListLog();
        var adapter = new AnsweringAdapter("""{"causes":[],"proposals":[],"summary":"Quiet week."}""");
        var runner = new RetroRunner(log, adapter, "home");

        var events = await runner.RunAsync("/p", [Run("r1", "T-1", 0)], new Dictionary<string, IReadOnlyList<string>>(), "opus", 2m).ToListAsync();

        Assert.Equal(log.Events, events);
        var started = Assert.IsType<RetroStarted>(events[0]);
        Assert.Equal(["r1"], started.RunIds);
        var finished = Assert.IsType<RetroFinished>(events[1]);
        Assert.Equal(("Quiet week.", 0.2m), (finished.Summary, finished.CostUsd));
        Assert.Equal(started.RunId, finished.RunId);
        Assert.True(adapter.Request!.ReadOnly);
        Assert.Equal(RetroRunner.Schema, adapter.Request.OutputSchema);
        Assert.Equal("/p", adapter.Request.WorkingDirectory);
        Assert.Contains("### Run r1", adapter.Request.Prompt);
    }

    [Fact]
    public void The_projection_follows_retros_and_their_decisions_per_project()
    {
        var projection = new RetroProjection();
        var seq = 0;
        void Apply(RunEvent e) => projection.Apply(new StoredEvent(++seq, e));

        Apply(new RetroStarted { RunId = "retro-1", OccurredAt = T0, ProjectPath = "/p", Agent = "claude-code" });
        Assert.True(projection.Latest("/p")!.IsRunning);
        Assert.Null(projection.LastFinished("/p"));

        Apply(new RetroFinished { RunId = "retro-1", ProjectPath = "/p", Agent = "claude-code" });
        Apply(new RetroDecided { RunId = "retro-1", ProposalId = "P1", Accepted = false, DecidedBy = "desktop" });

        var latest = projection.Latest("/p")!;
        Assert.False(latest.IsRunning);
        Assert.False(latest.Decisions["P1"].Accepted);
        Assert.Equal(T0, projection.LastFinished("/p"));
        Assert.Null(projection.Latest("/other"));
    }

    private static RetroSummary Summary(string project) => new()
    {
        RetroId = "retro-1", ProjectPath = project, StartedAt = T0,
        Started = new RetroStarted { RunId = "retro-1", ProjectPath = project, Agent = "claude-code" },
    };

    private sealed class AnsweringAdapter(string answer) : IAgentAdapter
    {
        public AgentRunRequest? Request { get; private set; }
        public string Name => "claude-code";

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Request = request;
            await Task.Yield();
            yield return new UsageReported { RunId = request.RunId, CostUsd = 0.2m };
            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Completed, Summary = answer };
        }
    }

    private sealed class ListLog : IEventLog
    {
        public List<RunEvent> Events { get; } = [];

        public Task<long> AppendAsync(RunEvent @event, CancellationToken cancellationToken = default)
        {
            Events.Add(@event);
            return Task.FromResult((long)Events.Count);
        }

        public IAsyncEnumerable<StoredEvent> ReadRunAsync(string runId, long afterSequence = 0, CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<StoredEvent>();

        public IAsyncEnumerable<StoredEvent> ReadAfterAsync(long afterSequence, CancellationToken cancellationToken = default) =>
            AsyncEnumerable.Empty<StoredEvent>();
    }
}

public sealed class ProjectInstructionsTests
{
    [Fact]
    public void Instructions_are_read_from_the_checkout_with_a_content_version()
    {
        var dir = Directory.CreateTempSubdirectory("galley-instr").FullName;
        Assert.Equal((null, null), ProjectInstructions.Read(dir));

        Directory.CreateDirectory(Path.Combine(dir, ".galley"));
        File.WriteAllText(Path.Combine(dir, ".galley", "instructions.md"), "- Run one command per call.\r\n");
        var (text, version) = ProjectInstructions.Read(dir);

        Assert.Equal("- Run one command per call.", text);
        Assert.Equal(ProjectInstructions.VersionOf("- Run one command per call.\n"), version);
        Assert.Equal(12, version!.Length);
    }

    [Fact]
    public void Agents_and_reviewers_get_the_instructions_in_their_prompt()
    {
        var ticket = new Ticket { Id = "T-1", Title = "x", Intent = ["works"], Body = "## Intent\n- works" };

        Assert.Contains("follow them:\n- One command per call.", RunCoordinator.BuildPrompt(ticket, instructions: "- One command per call.").Replace("\r\n", "\n"));
        Assert.Contains("report breaches of them as findings:\n- One command per call.",
            Core.Review.IntentReview.BuildPrompt(ticket, "diff", null, "- One command per call.").Replace("\r\n", "\n"));
        Assert.DoesNotContain("instructions for agents", RunCoordinator.BuildPrompt(ticket));
        Assert.Contains("the project's hold):\nTest first.", RunCoordinator.BuildPrompt(ticket, profileInstruction: "Test first.").Replace("\r\n", "\n"));
        Assert.DoesNotContain("how you work on this ticket", RunCoordinator.BuildPrompt(ticket));
    }

    [Fact]
    public void Failed_tool_calls_are_counted_and_kept_once_each()
    {
        var projection = new RunsProjection();
        var seq = 0;
        void Apply(RunEvent e) => projection.Apply(new StoredEvent(++seq, e));
        Apply(new RunStarted { RunId = "r1", TicketId = "T-1", TicketTitle = "x", Agent = "a", WorkingDirectory = "/p" });
        Apply(new WorktreeCreated { RunId = "r1", RepositoryRoot = "/p", Path = "/w", Branch = "b", BaseRef = "HEAD", BaseCommit = "c", InstructionsVersion = "abc" });
        foreach (var output in (string[])["Not allowed: git log", "Not allowed: git log", "File not found\nmore"])
        {
            Apply(new ToolResult { RunId = "r1", ToolCallId = "t", IsError = true, Output = output });
        }

        var run = projection.Find("r1")!;
        Assert.Equal(3, run.ToolErrorCount);
        Assert.Equal(["Not allowed: git log", "File not found"], run.ToolErrors);
        Assert.Equal("abc", run.InstructionsVersion);
    }
}
