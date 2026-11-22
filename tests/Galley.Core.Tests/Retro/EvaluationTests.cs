using Galley.Core.Events;
using Galley.Core.Retro;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Retro;

public sealed class EvaluationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 10, 0, 0, TimeSpan.Zero);

    private static RunSummary Run(string id, string ticket, int minutes = 0) => new()
    {
        RunId = id, TicketId = ticket, TicketTitle = ticket, Agent = "claude-code", WorkingDirectory = "/p", RepositoryRoot = "/p",
        BaseCommit = "base-" + id, StartedAt = T0.AddMinutes(minutes), FinishedAt = T0.AddMinutes(minutes + 1), Status = RunStatus.Completed,
    };

    private static RetroSummary Retro(params RetroDecided[] decisions) => new()
    {
        RetroId = "retro-1", ProjectPath = "/p", StartedAt = T0,
        Started = new RetroStarted { RunId = "retro-1", ProjectPath = "/p", Agent = "claude-code" },
        Finished = new RetroFinished
        {
            RunId = "retro-1", ProjectPath = "/p", Agent = "claude-code",
            Proposals = [new RetroProposal { Id = "P1", Title = "One command", Layer = ProposalLayer.Instructions, Change = "x", Evidence = ["a1", "a2", "b1", "gone1", "c1", "d1"] }],
        },
        Decisions = decisions.ToDictionary(d => d.ProposalId),
    };

    [Fact]
    public void An_r_ticket_leads_back_to_its_proposal_also_from_older_decisions()
    {
        var withId = Retro(new RetroDecided { RunId = "retro-1", ProposalId = "P1", Accepted = true, DecidedBy = "d", TicketId = "R-001" });
        var older = Retro(new RetroDecided { RunId = "retro-1", ProposalId = "P1", Accepted = true, DecidedBy = "d", Outcome = "Created ticket R-007" });

        Assert.Equal("P1", Evaluation.ProposalFor([withId], "R-001")!.Value.Proposal.Id);
        Assert.Equal("P1", Evaluation.ProposalFor([older], "R-007")!.Value.Proposal.Id);
        Assert.Null(Evaluation.ProposalFor([withId], "R-002"));
    }

    [Fact]
    public void Originals_are_one_repeatable_run_per_existing_ticket_in_evidence_order()
    {
        var proposal = Retro().Finished!.Proposals[0];
        var runs = new[]
        {
            Run("a1", "T-1"), Run("a2", "T-1", 5), Run("b1", "T-2") with { BaseCommit = null }, Run("gone1", "T-9"),
            Run("c1", "T-3") with { EvaluationId = "eval-0" }, Run("d1", "T-4"),
        };

        var originals = Evaluation.Originals(proposal, runs, ["T-1", "T-2", "T-3", "T-4"]);

        Assert.Equal(["a1", "d1"], originals.Select(r => r.RunId));
        Assert.Equal((0m, 0L), Evaluation.Estimate(originals, 2));
    }

    [Fact]
    public void Fewer_refusals_count_only_between_runs_of_the_same_agent_version()
    {
        var before = M(refusals: 3) with { AgentVersion = "2.1.326" };

        var same = Evaluation.Judge([Row(before, M(refusals: 0) with { AgentVersion = "2.1.326" })]);
        var other = Evaluation.Judge([Row(before, M(refusals: 0) with { AgentVersion = "2.2.0" })]); // its messages may be worded differently

        Assert.Equal(EvaluationVerdict.Better, same.Verdict);
        Assert.Equal(EvaluationVerdict.NoClearChange, other.Verdict);
        Assert.Contains("refusals not compared on 1 ticket", other.Reason);
    }

    private static EvaluationRow Row(RunMetrics before, params RunMetrics[] after) => new("T", before, after);

    private static RunMetrics M(bool? check = true, int met = 2, int total = 3, int findings = 1, int refusals = 1, RunStatus status = RunStatus.Completed) =>
        new("r", status, check, met, total, findings, refusals, refusals, null, 0, null);

    [Fact]
    public void Fewer_refusals_with_nothing_worse_is_better()
    {
        var report = Evaluation.Judge([Row(M(refusals: 3), M(refusals: 0)), Row(M(), M())]);

        Assert.Equal(EvaluationVerdict.Better, report.Verdict);
        Assert.Contains("refused tool calls 4 → 1", report.Reason);
    }

    [Fact]
    public void A_failed_check_or_less_intent_met_is_worse_even_with_fewer_refusals()
    {
        Assert.Equal(EvaluationVerdict.Worse, Evaluation.Judge([Row(M(refusals: 3), M(check: false, refusals: 0))]).Verdict);
        Assert.Equal(EvaluationVerdict.Worse, Evaluation.Judge([Row(M(met: 3), M(met: 2, refusals: 0))]).Verdict);
        Assert.Equal(EvaluationVerdict.Worse, Evaluation.Judge([Row(M(), M(status: RunStatus.Failed))]).Verdict);
    }

    [Fact]
    public void Measures_the_original_lacks_are_not_compared_and_repeats_are_averaged()
    {
        // An early original had no check and no review: the new run's passing check and met intent prove nothing.
        Assert.Equal(EvaluationVerdict.NoClearChange, Evaluation.Judge([Row(M(check: null, met: 0, total: 0, findings: 0), M(met: 3, findings: 2))]).Verdict);
        Assert.Equal(EvaluationVerdict.Better, Evaluation.Judge([Row(M(refusals: 2), M(refusals: 1), M(refusals: 2))]).Verdict); // 2 → 1.5
    }

    [Fact]
    public void The_report_waits_for_every_repeat_and_pairs_runs_by_ticket()
    {
        var started = new EvaluationStarted
        {
            RunId = "eval-1", ProjectPath = "/p", TicketId = "R-001", InstructionsBranch = "b", InstructionsVersion = "v",
            OriginalRunIds = ["a1", "d1"], Repeat = 1,
        };
        var runs = new List<RunSummary> { Run("a1", "T-1"), Run("d1", "T-4"), Run("e1", "T-1", 30) with { EvaluationId = "eval-1" } };

        var pending = Evaluation.Report(started, runs);
        Assert.Equal((EvaluationVerdict.Pending, "1 of 2 runs finished."), (pending.Verdict, pending.Reason));

        runs.Add(Run("e2", "T-4", 31) with { EvaluationId = "eval-1", Status = RunStatus.Running });
        Assert.Equal(EvaluationVerdict.Pending, Evaluation.Report(started, runs).Verdict);

        runs[^1] = runs[^1] with { Status = RunStatus.Completed };
        var done = Evaluation.Report(started, runs);
        Assert.Equal(EvaluationVerdict.NoClearChange, done.Verdict);
        Assert.Equal(["e1"], done.Rows[0].Evaluated.Select(m => m.RunId));
    }

    [Fact]
    public void Evaluation_runs_never_enter_the_plan()
    {
        var ticket = new TicketFile("/p/.galley/tickets/T-1.md", new Ticket { Id = "T-1", Title = "x", Body = "" }, null);
        var plan = Plan.Build([ticket], [Run("a1", "T-1"), Run("e1", "T-1", 30) with { EvaluationId = "eval-1", Status = RunStatus.Running }], _ => true);

        var item = Assert.Single(plan);
        Assert.Equal(("a1", 1, TicketState.NeedsYou), (item.LatestRun!.RunId, item.RunCount, item.State));
    }

    [Theory]
    [InlineData("This Bash command contains multiple operations. The following part requires approval: echo", true)]
    [InlineData("This command can't be checked before it runs", true)]
    [InlineData("Not allowed: git log --oneline", true)]
    [InlineData("Claude requested permissions to use Bash, but you haven't granted it yet.", true)]
    [InlineData("File does not exist.", false)]
    [InlineData("Exit code 1 cat: x: No such file or directory", false)]
    public void Refusals_are_told_apart_from_failures(string output, bool refusal) =>
        Assert.Equal(refusal, ToolInput.IsRefusal(output));
}
