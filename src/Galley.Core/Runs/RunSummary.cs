using Galley.Core.Agents;
using Galley.Core.Events;

namespace Galley.Core.Runs;

public enum RunStatus
{
    Running,
    Completed,
    Failed,
    Stopped,
}

/// <summary>The state of one run as derived from its events.</summary>
public sealed record RunSummary
{
    public required string RunId { get; init; }
    public required string TicketId { get; init; }
    public required string TicketTitle { get; init; }
    public required string Agent { get; init; }
    public string? Model { get; init; }
    public required string WorkingDirectory { get; init; }
    public int? HostProcessId { get; init; }
    public string? RepositoryRoot { get; init; }
    public string? Branch { get; init; }
    public string? WorktreePath { get; init; }
    public string? Commit { get; init; }

    /// <summary>
    /// The commit the run's branch stood at when the run ended: what was checked and reviewed. Set also when the
    /// run committed nothing itself (<see cref="Commit"/> is then null). Null for runs recorded before this was kept.
    /// </summary>
    public string? Head { get; init; }
    public int FilesChanged { get; init; }
    public int Insertions { get; init; }
    public int Deletions { get; init; }
    public RunStatus Status { get; init; } = RunStatus.Running;
    public required DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset LastEventAt { get; init; }
    public int ToolCalls { get; init; }
    public int Turns { get; init; }

    /// <summary>Input and output tokens of the agent (cache reads not counted).</summary>
    public long Tokens { get; init; }

    public decimal? CostUsd { get; init; }

    /// <summary>
    /// When the run's money was spent: one entry per report (the agent's, each review's), with the time it was
    /// reported. A review done again days later, or a run that works past midnight, counts on the day it happened.
    /// Empty for a run that reported no cost.
    /// </summary>
    public IReadOnlyList<(DateTimeOffset At, decimal Usd)> Spending { get; init; } = [];

    /// <summary>What the agent itself reported so far (without reviews), to tell a new report's share.</summary>
    public decimal AuthorCostUsd { get; init; }

    /// <summary>The agent started working: it reported its session.</summary>
    public bool AgentStarted { get; init; }

    /// <summary>The agent reported its cost in USD at least once.</summary>
    public bool CostReported { get; init; }

    /// <summary>
    /// The agent started, the run is over (or the Galley process that ran it is gone), and the agent never said
    /// what it cost: a crash, a kill after the grace period, a computer that went off. Cursor reports no USD at all,
    /// so this never applies to it.
    /// </summary>
    public bool CostUnknown(Func<RunSummary, bool> isHostAlive) =>
        AgentStarted && !CostReported && AgentNames.ReportsCost(Agent) && (Status != RunStatus.Running || !isHostAlive(this));

    /// <summary>
    /// What a run whose cost is unknown counts as: its whole budget, since it may have spent up to that. Null when
    /// the cost is known, or the run had no amount of its own (its cost is then simply unknown, shown as such).
    /// </summary>
    public decimal? EstimatedCostUsd(Func<RunSummary, bool> isHostAlive) =>
        BudgetUsd is > 0 and var budget && CostUnknown(isHostAlive) ? budget : null;

    /// <summary>The reported cost plus the estimate of a run that never reported it.</summary>
    public decimal CostOrEstimateUsd(Func<RunSummary, bool> isHostAlive) => (CostUsd ?? 0) + (EstimatedCostUsd(isHostAlive) ?? 0);

    /// <summary>What the run may spend in USD; while it runs, the rest of this is held from the daily budget.</summary>
    public decimal? BudgetUsd { get; init; }

    public string? Error { get; init; }

    /// <summary>The limit that paused the run (see <see cref="PauseReasons"/>); null when it was not paused.</summary>
    public string? PausedBy { get; init; }

    /// <summary>The agent's own session, so a paused run can go on in it.</summary>
    public string? SessionId { get; init; }

    /// <summary>A stop was requested and the run has not finished yet.</summary>
    public bool StopRequested { get; init; }

    /// <summary>During the run its agent reported a usage limit as used up (<see cref="UsageLimits.IsUsedUp"/>): a failure then is the limit's, not the work's.</summary>
    public bool HitUsageLimit { get; init; }

    public int Round { get; init; } = 1;

    /// <summary>The model Galley asked for (Model becomes what the agent reports, which may be a display name).</summary>
    public string? RequestedModel { get; init; }

    /// <summary>Set for runs that only evaluate an instructions change; they are not part of the plan.</summary>
    public string? EvaluationId { get; init; }

    /// <summary>The agent profile the run was started with, if any.</summary>
    public string? Profile { get; init; }

    /// <summary>The skills the agent got, and the names of those whose file it opened.</summary>
    public IReadOnlyList<SkillGiven> Skills { get; init; } = [];
    public IReadOnlyList<string> SkillsOpened { get; init; } = [];

    public string? ContinuesRunId { get; init; }
    public string? BaseRef { get; init; }
    public string? BaseCommit { get; init; }
    public string? BaseBranch { get; init; }
    public IReadOnlyList<string> BaseMergeConflicts { get; init; } = [];
    public string? Summary { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }
    public DateTimeOffset? PushedAt { get; init; }
    public TicketDecided? Decision { get; init; }

    /// <summary>The project's check after this run (null: not configured, or the run did not complete).</summary>
    public CheckFinished? Check { get; init; }

    /// <summary>The project's setup before the agent started (null: none configured, or a later round).</summary>
    public SetupFinished? Setup { get; init; }

    /// <summary>The reviewer's verdict on this run.</summary>
    public ReviewFinished? Review { get; init; }

    /// <summary>Findings of the review the owner decided are not problems.</summary>
    public IReadOnlyList<string> DismissedFindings { get; init; } = [];

    /// <summary>The review's findings that still stand: what a send back asks the agent to fix.</summary>
    public IReadOnlyList<string> OpenFindings => Review is { Error: null } review ? [.. review.Findings.Where(f => !DismissedFindings.Contains(f))] : [];

    public string? InstructionsVersion { get; init; }

    /// <summary>The agent tool's own version (e.g. Claude Code 2.1.326), as it reported.</summary>
    public string? AgentVersion { get; init; }

    /// <summary>The owner cleaned the worktree up; the run cannot be continued.</summary>
    public bool WorktreeRemoved { get; init; }

    /// <summary>Distinct failed tool calls (first lines, at most <see cref="RunsProjection.MaxToolErrors"/>), e.g. refused commands.</summary>
    public IReadOnlyList<string> ToolErrors { get; init; } = [];

    /// <summary>All failed tool calls, counted.</summary>
    public int ToolErrorCount { get; init; }

    /// <summary>Failed tool calls that were refused for lack of permission.</summary>
    public int ToolRefusals { get; init; }
}

/// <summary>
/// Builds run summaries from the event log. Views never store their own state:
/// they replay events through this projection.
/// </summary>
public sealed class RunsProjection
{
    public const int MaxToolErrors = 8;

    private readonly Dictionary<string, RunSummary> _runs = [];

    private readonly Dictionary<string, LimitsReported> _limits = [];

    public long LastSequence { get; private set; }

    /// <summary>Events in the log this version could not read (see <see cref="UnknownEvent"/>).</summary>
    public int UnknownEvents { get; private set; }

    /// <summary>The latest usage limits reported by each agent.</summary>
    public IReadOnlyDictionary<string, LimitsReported> Limits => _limits;

    public IReadOnlyCollection<RunSummary> Runs => _runs.Values;

    public RunSummary? Find(string runId) => _runs.GetValueOrDefault(runId);

    /// <summary>Applies one event and returns the summary of the run it changed, if any.</summary>
    public RunSummary? Apply(StoredEvent stored)
    {
        LastSequence = Math.Max(LastSequence, stored.Sequence);
        var e = stored.Event;

        if (e is LimitsReported limits
            && (!_limits.TryGetValue(limits.Agent, out var known) || known.OccurredAt <= limits.OccurredAt))
        {
            _limits[limits.Agent] = limits;
        }

        if (e is RunStarted started)
        {
            return _runs[e.RunId] = new RunSummary
            {
                RunId = e.RunId,
                TicketId = started.TicketId,
                TicketTitle = started.TicketTitle,
                Agent = started.Agent,
                Model = started.Model,
                WorkingDirectory = started.WorkingDirectory,
                HostProcessId = started.HostProcessId,
                Round = started.Round,
                ContinuesRunId = started.ContinuesRunId,
                RequestedModel = started.Model,
                BudgetUsd = started.BudgetUsd,
                EvaluationId = started.EvaluationId,
                Profile = started.Profile,
                StartedAt = e.OccurredAt,
                LastEventAt = e.OccurredAt,
            };
        }

        if (e is UnknownEvent)
        {
            UnknownEvents++;
            return null; // from a newer Galley, or damaged: skipped and counted
        }

        if (!_runs.TryGetValue(e.RunId, out var run))
        {
            return null; // events of a run whose start is not in the log are ignored
        }

        run = run with { LastEventAt = e.OccurredAt };
        run = e switch
        {
            WorktreeCreated w => run with
            {
                RepositoryRoot = w.RepositoryRoot,
                Branch = w.Branch,
                WorktreePath = w.Path,
                BaseRef = w.BaseRef,
                BaseCommit = w.BaseCommit,
                BaseBranch = w.BaseBranch,
                InstructionsVersion = w.InstructionsVersion,
                Skills = w.Skills,
            },
            BaseBranchMerged m => run with { BaseMergeConflicts = m.Conflicts },
            WorkspaceRemoved => run with { WorktreePath = null, WorktreeRemoved = true },
            BranchPushed => run with { PushedAt = e.OccurredAt },
            // The branch the pull request goes into is the run's base from then on (it may differ from where the run started).
            PullRequestOpened pr => run with { PullRequestNumber = pr.Number, PullRequestUrl = pr.Url, BaseBranch = pr.BaseBranch ?? run.BaseBranch },
            TicketDecided d => run with { Decision = d },
            CheckFinished c => run with { Check = c },
            SetupFinished s => run with { Setup = s },

            // The review is part of the run, so its cost is too (the author's cost comes first, in usage).
            // A review done again keeps the owner's dismissals of the findings it repeats word for word.
            ReviewFinished r => run with { Review = r, CostUsd = (run.CostUsd ?? 0) + (r.CostUsd ?? 0), Spending = r.CostUsd is > 0 and var reviewCost ? [.. run.Spending, (r.OccurredAt, reviewCost)] : run.Spending, DismissedFindings = [.. run.DismissedFindings.Where(r.Findings.Contains)] },
            FindingDecided d => run with
            {
                DismissedFindings = d.Dismissed
                    ? [.. run.DismissedFindings.Where(f => f != d.Finding), d.Finding]
                    : [.. run.DismissedFindings.Where(f => f != d.Finding)],
            },
            AgentSessionStarted s => run with { AgentStarted = true, Model = s.Model ?? run.Model, AgentVersion = s.AgentVersion ?? run.AgentVersion, SessionId = s.SessionId.Length > 0 ? s.SessionId : run.SessionId },
            BranchHeadRecorded h => run with { Head = h.Commit },
            ChangesCommitted c => run with
            {
                Commit = c.Commit,
                Head = c.Commit,
                FilesChanged = c.FilesChanged,
                Insertions = c.Insertions,
                Deletions = c.Deletions,
            },
            ToolCall t => run with
            {
                ToolCalls = run.ToolCalls + 1,
                SkillsOpened = run.Skills.Where(s => !run.SkillsOpened.Contains(s.Name) && Skills.RunSkills.Opens(t.InputJson, s.Name)).Select(s => s.Name).ToList() is { Count: > 0 } opened
                    ? [.. run.SkillsOpened, .. opened]
                    : run.SkillsOpened,
            },
            ToolResult { IsError: true } r => run with
            {
                ToolErrorCount = run.ToolErrorCount + 1,
                ToolRefusals = run.ToolRefusals + (ToolInput.IsRefusal(r.Output) ? 1 : 0),
                ToolErrors = run.ToolErrors.Count >= MaxToolErrors || run.ToolErrors.Contains(ToolInput.FirstLine(r.Output))
                    ? run.ToolErrors
                    : [.. run.ToolErrors, ToolInput.FirstLine(r.Output)],
            },
            StopRequested => run with { StopRequested = run.Status == RunStatus.Running },
            LimitsReported l => run with { HitUsageLimit = run.HitUsageLimit || l.Windows.Any(UsageLimits.IsUsedUp) },
            // The agent reports its total so far; what is new since its last report is what was spent now.
            UsageReported u => run with
            {
                Turns = u.Turns, CostUsd = u.CostUsd, Tokens = u.InputTokens + u.OutputTokens, CostReported = run.CostReported || u.CostUsd is not null,
                AuthorCostUsd = u.CostUsd ?? run.AuthorCostUsd,
                Spending = u.CostUsd is { } total && total - run.AuthorCostUsd > 0 ? [.. run.Spending, (u.OccurredAt, total - run.AuthorCostUsd)] : run.Spending,
            },
            RunFinished f => run with
            {
                Status = f.Outcome switch
                {
                    RunOutcome.Completed => RunStatus.Completed,
                    RunOutcome.Stopped => RunStatus.Stopped,
                    _ => RunStatus.Failed,
                },
                FinishedAt = e.OccurredAt,
                Error = f.Error,
                PausedBy = f.Paused,
                Summary = f.Summary,
                StopRequested = false,
            },
            _ => run,
        };

        return _runs[e.RunId] = run;
    }
}
