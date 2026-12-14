using System.Globalization;
using System.Text;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Assistant;

/// <summary>One registered project with its plan.</summary>
public sealed record ProjectState(ProjectConfig Config, IReadOnlyList<PlanItem> Items, IReadOnlyList<TicketFile> TicketFiles)
{
    public string Name => Config.DisplayName;
}

/// <summary>
/// A read-only snapshot of Galley (projects, plans, runs, costs) built from the event log and the
/// config, written out as short text for the Assistant's tools.
/// </summary>
public sealed class GalleyState
{
    private GalleyState(GalleyConfig config, RunsProjection runs, IReadOnlyList<ProjectState> projects, Func<RunSummary, bool> isHostAlive, IReadOnlyList<(DateTimeOffset At, decimal Usd)> otherCosts,
        Galley.Core.Planning.WorkPlanProjection plans)
    {
        Plans = plans;
        OtherCosts = otherCosts;
        Config = config;
        Runs = runs;
        Projects = projects;
        IsHostAlive = isHostAlive;
    }

    public GalleyConfig Config { get; }
    public RunsProjection Runs { get; }
    public IReadOnlyList<ProjectState> Projects { get; }
    public Func<RunSummary, bool> IsHostAlive { get; }
    public Galley.Core.Planning.WorkPlanProjection Plans { get; }

    /// <summary>Where the project's approved plan stands, or null when it has none.</summary>
    public Galley.Core.Planning.WorkPlanProgress? PlanProgress(ProjectState project) =>
        Plans.Approved(project.Config.Path) is { } plan
            ? Galley.Core.Planning.WorkPlanProgress.Of(plan, project.Items, Runs.Runs.Where(r => Plan.BelongsTo(r, project.Config.Path)), IsHostAlive, project.Config.BudgetUsd ?? 1.00m)
            : null;

    /// <summary>Every request the Assistant made, with its decision.</summary>
    public IReadOnlyList<AssistantRequestState> AssistantRequests { get; private init; } = [];

    /// <summary>What the owner clicked in the app and did not work, oldest first.</summary>
    public IReadOnlyList<ActionFailed> FailedActions { get; private init; } = [];

    /// <summary>What retros and the Assistant cost; part of the daily budget.</summary>
    public IReadOnlyList<(DateTimeOffset At, decimal Usd)> OtherCosts { get; }

    public static async Task<GalleyState> LoadAsync(IEventLog eventLog, string configPath, Func<RunSummary, bool>? isHostAlive = null)
    {
        isHostAlive ??= HostProcess.IsAlive;
        var config = await GalleyConfig.LoadAsync(configPath);
        var runs = new RunsProjection();
        var retros = new Galley.Core.Retro.RetroProjection();
        var assistant = new AssistantProjection();
        var plans = new Galley.Core.Planning.WorkPlanProjection();
        var failed = new List<ActionFailed>();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            plans.Apply(stored);
            runs.Apply(stored);
            retros.Apply(stored);
            assistant.Apply(stored);
            if (stored.Event is ActionFailed failure)
            {
                failed.Add(failure);
            }
        }

        var projects = new List<ProjectState>();
        foreach (var project in config.Projects)
        {
            var files = await TicketStore.LoadAsync(project.Path);
            var items = Plan.Build(files, runs.Runs.Where(r => Plan.BelongsTo(r, project.Path)), isHostAlive);
            projects.Add(new ProjectState(project, items, files));
        }

        return new GalleyState(config, runs, projects, isHostAlive, [.. CostSummary.Other(retros, assistant)], plans)
        {
            FailedActions = failed,
            AssistantRequests = [.. assistant.Conversations.SelectMany(c => c.Requests)],
        };
    }

    /// <summary>A project by name (case-insensitive) or path; with one project, that one.</summary>
    public ProjectState? FindProject(string? nameOrPath)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath))
        {
            return Projects.Count == 1 ? Projects[0] : null;
        }

        return Projects.FirstOrDefault(p => string.Equals(p.Name, nameOrPath.Trim(), StringComparison.OrdinalIgnoreCase))
            ?? Projects.FirstOrDefault(p => ProjectPaths.Same(p.Config.Path, nameOrPath.Trim()));
    }

    public string ProjectNotFound(string? nameOrPath) =>
        $"No project '{nameOrPath}'. Projects: {string.Join(", ", Projects.Select(p => p.Name))}.";

    /// <summary>Why work that may spend <paramref name="plannedUsd"/> cannot start now (the daily budget), or null.</summary>
    public string? BudgetRefusal(decimal plannedUsd, DateTimeOffset now)
    {
        var (spent, reserved) = DailyBudget.Today(Runs.Runs, OtherCosts, now, TimeZoneInfo.Local, IsHostAlive);
        return DailyBudget.Refusal(Config.DailyBudgetUsd, spent, reserved, plannedUsd);
    }

    /// <summary>What is left of today's budget after what was spent and what running work holds, in whole cents; null = no daily limit.</summary>
    public decimal? LeftToday(DateTimeOffset now)
    {
        var (spent, reserved) = DailyBudget.Today(Runs.Runs, OtherCosts, now, TimeZoneInfo.Local, IsHostAlive);
        return DailyBudget.Left(Config.DailyBudgetUsd, spent, reserved);
    }

    /// <summary>
    /// Why a run that is going on must pause: the day's budget, as it is set now, no longer covers what the run
    /// was started under. Null when it does, and without a daily limit. The run's own cost so far is not known
    /// while it works (the agent reports it at the end), so this goes by what the run may spend.
    /// </summary>
    /// <param name="openBudget">The run has no amount of its own and uses what was left of the day.</param>
    /// <param name="granted">What the run may spend; null = it was started without any limit.</param>
    public string? NoLongerCovers(bool openBudget, decimal? granted, DateTimeOffset now)
    {
        var daily = Config.DailyBudgetUsd;
        var (spent, reserved) = DailyBudget.Today(Runs.Runs, OtherCosts, now, TimeZoneInfo.Local, IsHostAlive);
        return DailyBudget.Covers(daily, spent, reserved, openBudget, granted) ? null
            : Invariant($"the daily budget was lowered to ${daily:0.00} (${spent:0.00} spent today), which no longer covers this run. Raise it and click Resume paused to go on.");
    }

    /// <summary>One line once most of today's budget is spent or held, else null.</summary>
    public string? BudgetWarning(DateTimeOffset now)
    {
        var (spent, reserved) = DailyBudget.Today(Runs.Runs, OtherCosts, now, TimeZoneInfo.Local, IsHostAlive);
        return DailyBudget.Warning(Config.DailyBudgetUsd, spent, reserved);
    }

    public string Overview(DateTimeOffset now)
    {
        var text = new StringBuilder();
        var cost = CostSummary.Of(Runs.Runs, now, TimeZoneInfo.Local, OtherCosts, IsHostAlive);
        text.AppendLine(Config.DailyBudgetUsd > 0
            ? Invariant($"Today: ${cost.TodayUsd:0.00} of the ${Config.DailyBudgetUsd:0.00} daily budget (runs, reviews, retros and the Assistant; Cursor runs use the Cursor plan and are not counted).")
            : Invariant($"Today: ${cost.TodayUsd:0.00} spent; the owner set no daily budget (runs, reviews, retros and the Assistant; Cursor runs use the Cursor plan and are not counted)."));
        if (Config.RoundLimit > 0)
        {
            text.AppendLine($"Round limit: {Config.RoundLimit} per ticket. A ticket at the limit should be merged, dropped or rethought; propose another send back only when the owner asks for it.");
        }

        text.AppendLine(Delegation.Describe(Config));
        if (Config.Profiles.Count > 0)
        {
            text.AppendLine("Agent profiles (pick one by name when you start a run or plan a ticket):");
            foreach (var p in Config.Profiles)
            {
                text.AppendLine($"  - {p.Name}: {p.Agent}{(p.Model is null ? "" : " " + p.Model)}{(p.BudgetUsd is { } usd ? Invariant($", ${usd:0.00} per run") : "")}{(p.Skills.Count == 0 ? "" : $"; skills: {string.Join(", ", p.Skills)}")}{(string.IsNullOrWhiteSpace(p.UseFor) ? "" : $"; for: {p.UseFor.Trim().ReplaceLineEndings(" ")}")}");
            }
        }

        foreach (var project in Projects)
        {
            var counts = project.Items.GroupBy(i => i.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {StateName(g.Key)}");
            text.AppendLine($"- {project.Name} ({project.Config.Path}): {string.Join(", ", counts)}{(ProjectMap.Exists(project.Config.Path) ? "" : "; no map for agents yet")}; setup: {project.Config.Setup ?? "none"}; check: {project.Config.Check ?? "none"}; agents may run: {(project.Config.Allow.Count == 0 ? "no command" : string.Join(", ", project.Config.Allow))}");
            if (Plans.Pending(project.Config.Path) is { } waiting)
            {
                text.AppendLine($"  - a plan waits for the owner's approval: \"{waiting.Proposed.Goal}\" ({waiting.Proposed.Tickets.Count} tickets)");
            }

            if (Plans.Goal(project.Config.Path) is { } goal)
            {
                var spent = Galley.Core.Planning.Goals.SpentUsd(goal, Runs.Runs.Where(r => Plan.BelongsTo(r, project.Config.Path)), IsHostAlive);
                text.AppendLine(Invariant($"  - goal (your plans inside it are approved without the owner): \"{goal.Set.Text}\": ${spent:0.00} of ${goal.Set.BudgetUsd:0.00} spent")
                    + (goal.IsDisputed ? $"; the acceptance check refused it {goal.Refusals.Count} times, so it waits for the owner: plan and claim nothing more"
                        : goal.Claim is not null ? "; said to be reached, the acceptance check is reading the code: propose nothing until it answers"
                        : goal.Refusals.Count > 0 ? $"; the acceptance check refused it {goal.Refusals.Count} of {Galley.Core.Planning.Goals.MaxRefusals} times, last missing: {string.Join("; ", goal.Refusals[^1].Missing)}"
                        : ""));
            }

            if (PlanProgress(project) is { IsActive: true } plan)
            {
                text.AppendLine(Invariant($"  - plan in progress: \"{plan.Plan.Proposed.Goal}\": {plan.Merged} of {plan.Tickets.Count} merged, ") + plan.SpentText);
                foreach (var ticket in plan.Tickets)
                {
                    text.AppendLine($"    - {ticket.TicketId} {ticket.Ticket.Title}: {ticket.Status.ToString().ToLowerInvariant()}{(ticket.WaitsFor.Count > 0 ? " (waits for " + string.Join(", ", ticket.WaitsFor) + ")" : "")}");
                }
            }
            foreach (var item in project.Items.Where(i => i.State is TicketState.NeedsYou or TicketState.InReview or TicketState.Running or TicketState.Failed))
            {
                text.AppendLine($"  - {Line(item)}");
            }
        }

        // What the owner saw fail in the app in the last day: he may ask "why did the merge not work?".
        var lately = FailedActions.Where(f => now - f.OccurredAt < TimeSpan.FromDays(1)).TakeLast(5).ToList();
        if (lately.Count > 0)
        {
            text.AppendLine("Actions the owner clicked in the app that did not work (newest last; the message is what he saw):");
            foreach (var failure in lately)
            {
                var where = string.Join(" ", new[] { failure.TicketId, failure.ProjectPath is { } path ? $"({FindProject(path)?.Name ?? path})" : null }.Where(s => s is not null));
                text.AppendLine($"  - {failure.OccurredAt.ToLocalTime():HH:mm} {where}: {failure.Error.ReplaceLineEndings(" ")}");
            }
        }

        return text.ToString().TrimEnd();
    }

    public string PlanText(ProjectState project)
    {
        var text = new StringBuilder($"{project.Name} ({project.Config.Path})\n");
        foreach (var item in project.Items.OrderBy(i => i.State).ThenBy(i => i.TicketId, StringComparer.Ordinal))
        {
            text.AppendLine($"- {Line(item)}");
        }

        var broken = project.TicketFiles.Where(f => f.Error is not null).ToList();
        if (broken.Count > 0)
        {
            text.AppendLine($"Unreadable ticket files: {string.Join(", ", broken.Select(f => Path.GetFileName(f.Path)))}");
        }

        return text.ToString().TrimEnd();
    }

    public string TicketText(ProjectState project, string ticketId)
    {
        if (project.Items.FirstOrDefault(i => string.Equals(i.TicketId, ticketId, StringComparison.OrdinalIgnoreCase)) is not { } item)
        {
            return $"No ticket {ticketId} in {project.Name}.";
        }

        var text = new StringBuilder($"{item.TicketId}: {item.Title} — {StateName(item.State)}\n");
        if (item.Intent.Count > 0)
        {
            text.AppendLine("Intent:");
            foreach (var line in item.Intent)
            {
                text.AppendLine($"- {line}");
            }
        }

        if (item.PullRequestUrl is not null)
        {
            text.AppendLine($"Pull request #{item.PullRequestNumber}: {item.PullRequestUrl}");
        }

        if (item.Decision is { } decision)
        {
            text.AppendLine($"Decision: {decision.Decision} by {decision.DecidedBy}{(decision.Note is null ? "" : $" ({decision.Note})")}");
        }

        foreach (var run in Runs.Runs.Where(r => r.TicketId == item.TicketId && r.EvaluationId is null && Plan.BelongsTo(r, project.Config.Path)).OrderBy(r => r.StartedAt))
        {
            text.AppendLine(Invariant($"Run {run.RunId} (round {run.Round}, {run.Agent} {run.Model}{(run.Profile is null ? "" : $", profile {run.Profile}")}): {run.Status.ToString().ToLowerInvariant()}{(run.Error is null ? "" : $" — {run.Error}")}, {Cost(run)}"));
            if (run.Check is { } check)
            {
                text.AppendLine($"  check `{check.Command}`: {(check.Passed ? "passed" : "FAILED")}");
            }

            if (run.Review is { Error: null } review)
            {
                text.AppendLine($"  review: {review.Intent.Count(v => v.Status == IntentStatus.Met)}/{review.Intent.Count} intent lines met");
                foreach (var verdict in review.Intent.Where(v => v.Status != IntentStatus.Met))
                {
                    text.AppendLine($"    {verdict.Status.ToString().ToLowerInvariant()}: {verdict.Line} — {verdict.Reason}");
                }

                foreach (var finding in review.Findings)
                {
                    text.AppendLine($"    finding{(run.DismissedFindings.Contains(finding) ? " (dismissed by the owner: not a problem)" : "")}: {finding}");
                }

                foreach (var note in review.Notes)
                {
                    text.AppendLine($"    note (does not block a merge): {note}");
                }
            }
        }

        return text.ToString().TrimEnd();
    }

    public string RunningText()
    {
        var running = Runs.Runs.Where(r => r.Status == RunStatus.Running && IsHostAlive(r)).OrderBy(r => r.StartedAt).ToList();
        return running.Count == 0
            ? "Nothing is running."
            : string.Join("\n", running.Select(r => $"- {r.RunId}: {r.TicketId} {r.TicketTitle} ({r.Agent} {r.Model}){(r.EvaluationId is null ? "" : " [evaluation]")}"));
    }

    private static string Line(PlanItem item) =>
        $"{item.TicketId} {item.Title} — {StateName(item.State)}{(item.PullRequestNumber is { } pr ? $" (PR #{pr})" : "")}"
        + (item.LatestRun is { } run ? Invariant($", {item.RunCount} run(s), latest {run.Agent} {run.Model}") : "");

    private static string StateName(TicketState state) => state switch
    {
        TicketState.NeedsYou => "needs the owner",
        TicketState.InReview => "pull request open",
        _ => state.ToString().ToLowerInvariant(),
    };

    private string Cost(RunSummary run) =>
        run.EstimatedCostUsd(IsHostAlive) is { } guess ? Invariant($"cost not reported, counted as its whole budget ${guess:0.00} (an estimate)")
        : run.CostUnknown(IsHostAlive) ? "cost not reported (unknown)"
        : run.CostUsd is { } c ? Invariant($"${c:0.000}") : run.Tokens > 0 ? $"{run.Tokens} tokens" : "no cost";

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
