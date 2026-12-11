using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Retro;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Desktop.ViewModels;

/// <summary>A line of PROFILE or ALLOWED TO on the Agents screen.</summary>
public sealed record ProfileLineViewModel(string Label, string Value, bool Allowed = true, string Note = "")
{
    public string Box => Allowed ? "☑" : "☐";
    public string NoteText => Note.Length > 0 ? " · " + Note : "";
}

/// <summary>One week in the track record: how many runs, and whether it had the most send-backs.</summary>
public sealed record WeekBarViewModel(double Height, bool Worst, string Tip);

/// <summary>
/// An agent on the project (concept 3e: Stations): a role (author, reviewer, retro) played by an agent and
/// model, with its results: what the project really used, next to the profiles the owner set up.
/// </summary>
public sealed partial class AgentRowViewModel : ObservableObject
{
    public required string Key { get; init; }
    public required string Role { get; init; }
    public required string AgentModel { get; init; }
    public required string Uses { get; init; }
    public required string Reads { get; init; }
    public required string AcceptFirst { get; init; }
    public required string AverageCost { get; init; }
    public required string TodayCost { get; init; }
    public required string Now { get; init; }
    public bool IsWorking { get; init; }
    public required IReadOnlyList<ProfileLineViewModel> Profile { get; init; }
    public required IReadOnlyList<ProfileLineViewModel> Allowed { get; init; }
    public required string InstructionsTitle { get; init; }
    public required string InstructionsText { get; init; }
    public required string InstructionsFooter { get; init; }
    public required IReadOnlyList<WeekBarViewModel> Weeks { get; init; }
    public required string WeeksLegend { get; init; }
    public required IReadOnlyList<ProfileLineViewModel> Record { get; init; }

    [ObservableProperty] public partial bool IsExpanded { get; set; }
}

public sealed partial class MainWindowViewModel
{
    private const int RecordDays = 30;

    public ObservableCollection<AgentRowViewModel> AgentRows { get; } = [];
    public bool IsAgentsScreen => SelectedProject is not null && Screen == ProjectScreen.Agents;

    private string? _expandedAgentKey;

    [RelayCommand]
    private void ShowAgents()
    {
        ShowRuns();
        Screen = ProjectScreen.Agents;
    }

    [RelayCommand]
    private void ExpandAgentRow(AgentRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        _expandedAgentKey = _expandedAgentKey == row.Key ? null : row.Key;
        foreach (var r in AgentRows)
        {
            r.IsExpanded = r.Key == _expandedAgentKey;
        }
    }

    private string? _agentsKey;

    /// <summary>Rebuilds the rows only when runs, reviews or retros changed, so an opened row stays still.</summary>
    private void RefreshAgentsIfChanged()
    {
        if (!IsAgentsScreen || SelectedProject is not { } project)
        {
            return;
        }

        var key = $"{project.Path}|{_projection.Runs.Count}|{_projection.Runs.Select(r => r.LastEventAt).DefaultIfEmpty().Max()}|{_retros.Retros.Count}|{_retros.Retros.Sum(r => r.Decisions.Count)}|{project.Config?.GetHashCode()}";
        if (key != _agentsKey)
        {
            _agentsKey = key;
            RefreshAgents();
        }
    }

    private void RefreshAgents()
    {
        RefreshProfileCards();
        if (!IsAgentsScreen || SelectedProject is not { } project)
        {
            return;
        }

        SyncProjectCommands();

        var now = _now();
        var since = now.AddDays(-RecordDays);
        var today = DateOnly.FromDateTime(now.ToLocalTime().DateTime);
        var config = project.Config;
        var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path) && r.EvaluationId is null).ToList();
        var (instructions, version) = ProjectInstructions.Read(project.Path);
        var instructionsText = instructions ?? $"No instructions yet. Galley adds {ProjectInstructions.RelativePath} to every run's and reviewer's prompt; a retro can propose them.";
        var usedIn = version is null ? 0 : runs.Count(r => r.InstructionsVersion == version);
        var lastChange = _retros.Retros.Where(r => ProjectPaths.Same(r.ProjectPath, project.Path) && r.Finished is not null)
            .SelectMany(r => r.Finished!.Proposals.Where(p => p.Layer == ProposalLayer.Instructions && r.Decisions.TryGetValue(p.Id, out var d) && d.Accepted)
                .Select(p => (p.Id, r.Decisions[p.Id].OccurredAt)))
            .OrderByDescending(x => x.OccurredAt).FirstOrDefault();
        var instructionsFooter = string.Join(" · ", new[]
        {
            version is null ? null : "version " + version,
            lastChange.Id is null ? null : $"retro change {lastChange.Id} approved {ProjectViewModel.Ago(now - lastChange.OccurredAt)} ago (applies once its ticket is merged)",
            version is null ? null : $"used in {usedIn} run{(usedIn == 1 ? "" : "s")}",
        }.Where(x => x is not null));

        var rows = new List<AgentRowViewModel>();
        var reviewer = (Agent: config?.ReviewAgent ?? AgentNames.ClaudeCode, Model: IntentReview.ReviewerModel(config?.Model, config?.ReviewModel, config?.ReviewAgent ?? AgentNames.ClaudeCode));

        // Authors: every agent · model the project's runs used, and the project's default.
        var defaultAuthor = (Agent: config?.Agent ?? AgentNames.ClaudeCode, Model: config?.Model ?? "default");
        var authors = runs.GroupBy(r => (r.Agent, Model: r.RequestedModel ?? r.Model ?? "default")).ToDictionary(g => g.Key, g => g.ToList());
        if (!authors.ContainsKey(defaultAuthor))
        {
            authors[defaultAuthor] = [];
        }

        foreach (var ((agent, model), mine) in authors.OrderByDescending(a => a.Key == defaultAuthor).ThenByDescending(a => a.Value.Count))
        {
            var recent = mine.Where(r => r.StartedAt >= since).ToList();
            var firstRounds = recent.Where(r => r.Round == 1 && r.Decision is not null).ToList();
            var running = mine.Where(r => r.Status == RunStatus.Running && _isHostAlive(r)).Select(r => r.TicketId).ToList(); // not abandoned runs
            var perTicketRounds = recent.GroupBy(r => r.TicketId).Select(g => g.Max(r => r.Round)).ToList();
            var causes = CausesOf(project.Path, recent);
            rows.Add(new AgentRowViewModel
            {
                Key = $"author|{agent}|{model}",
                Role = "author",
                AgentModel = $"{agent} · {model}",
                Uses = (agent, model) == defaultAuthor ? "project default" : $"chosen for {mine.Select(r => r.TicketId).Distinct().Count()} tickets",
                Reads = $"{ProjectInstructions.RelativePath} · ticket · intent",
                AcceptFirst = firstRounds.Count == 0 ? "—" : Percent(firstRounds.Count(r => r.Decision!.Decision == TicketDecision.Merged), firstRounds.Count),
                AverageCost = Average(recent.Select(r => (r.CostUsd, r.Tokens))),
                TodayCost = Sum(mine.Where(r => DateOnly.FromDateTime(r.StartedAt.ToLocalTime().DateTime) == today).Select(r => (r.CostUsd, r.Tokens))),
                Now = running.Count == 0 ? "idle" : string.Join(", ", running),
                IsWorking = running.Count > 0,
                Profile =
                [
                    new("Tool", ToolName(agent)),
                    new("Model", model),
                    new("Budget", config?.BudgetUsd is { } budget ? $"{Money(budget)} / run · stop at limit" : AgentNames.ReportsCost(agent) ? "none set" : "no cost reported (plan)"),
                    new("Time limit", config?.TimeLimitMinutes is { } minutes ? $"{minutes} min" : agent == AgentNames.Cursor ? "20 min (default)" : "none set"),
                    new("Reviewed by", reviewer.Model is null ? "nobody (review off)" : $"{reviewer.Agent} · {reviewer.Model}"),
                    new("Setup", config?.Setup ?? "none set"),
                    new("Check", config?.Check ?? "none set"),
                ],
                Allowed =
                [
                    new("Edit files in its worktree", ""),
                    .. (config?.Allow ?? []).Select(a => new ProfileLineViewModel("Run " + a, "")),
                    new("Run other commands", "", false, "refused"),
                    new("Touch files outside its worktree", "", false, agent == AgentNames.Cursor ? "the run is stopped" : "refused"),
                    new("Push or merge", "", false, "your click"),
                ],
                InstructionsTitle = ProjectInstructions.RelativePath,
                InstructionsText = instructionsText,
                InstructionsFooter = instructionsFooter,
                Weeks = WeeksOf(recent, now),
                WeeksLegend = "runs per week · red = most sent back",
                Record =
                [
                    new("runs", recent.Count.ToString(CultureInfo.InvariantCulture)),
                    new("accepted 1st round", firstRounds.Count(r => r.Decision!.Decision == TicketDecision.Merged).ToString(CultureInfo.InvariantCulture)),
                    new("avg rounds", perTicketRounds.Count == 0 ? "—" : perTicketRounds.Average().ToString("0.0", CultureInfo.InvariantCulture)),
                    new("top cause", causes.Count == 0 ? "—" : causes.GroupBy(c => c).MaxBy(g => g.Count())!.Key),
                ],
            });
        }

        // The reviewer: the configured one and any other that reviewed runs.
        var reviews = runs.Where(r => r.Review is not null).GroupBy(r => (r.Review!.Agent, Model: r.Review.Model ?? "default")).ToDictionary(g => g.Key, g => g.ToList());
        if (reviewer.Model is { } reviewerModel && !reviews.Keys.Any(k => k.Agent == reviewer.Agent && (k.Model == reviewerModel || k.Model.Contains(reviewerModel, StringComparison.OrdinalIgnoreCase))))
        {
            reviews[(reviewer.Agent, reviewerModel)] = [];
        }

        foreach (var ((agent, model), mine) in reviews.OrderByDescending(r => r.Value.Count))
        {
            var recent = mine.Where(r => r.StartedAt >= since).ToList();
            var findings = recent.Where(r => r.Review!.Error is null).ToList();
            rows.Add(new AgentRowViewModel
            {
                Key = $"reviewer|{agent}|{model}",
                Role = "reviewer",
                AgentModel = $"{agent} · {model}",
                Uses = agent == reviewer.Agent && (model == reviewer.Model || (reviewer.Model is { } m && model.Contains(m, StringComparison.OrdinalIgnoreCase))) ? "project reviewer" : "reviewed before",
                Reads = "intent · diff · check · read-only",
                AcceptFirst = "—",
                AverageCost = Average(recent.Select(r => (r.Review!.CostUsd, 0L))),
                TodayCost = Sum(mine.Where(r => DateOnly.FromDateTime(r.StartedAt.ToLocalTime().DateTime) == today).Select(r => (r.Review!.CostUsd, 0L))),
                Now = "idle",
                Profile =
                [
                    new("Tool", ToolName(agent)),
                    new("Model", model),
                    new("Reviews", "every run with a branch, after the check"),
                    new("Judges", "each intent line: met, partly, missed; lists findings"),
                ],
                Allowed =
                [
                    new("Read files in the worktree", ""),
                    new("Edit files", "", false, "read-only tools"),
                    new("Run commands", "", false, "read-only tools"),
                ],
                InstructionsTitle = ProjectInstructions.RelativePath,
                InstructionsText = instructionsText,
                InstructionsFooter = instructionsFooter,
                Weeks = WeeksOf(recent, now),
                WeeksLegend = "reviews per week · red = most sent back",
                Record =
                [
                    new("reviews", recent.Count.ToString(CultureInfo.InvariantCulture)),
                    new("not done", recent.Count(r => r.Review!.Error is not null).ToString(CultureInfo.InvariantCulture)),
                    new("findings per review", findings.Count == 0 ? "—" : findings.Average(r => r.Review!.Findings.Count).ToString("0.0", CultureInfo.InvariantCulture)),
                    new("intent lines missed", findings.Sum(r => r.Review!.Intent.Count(v => v.Status == IntentStatus.Missed)).ToString(CultureInfo.InvariantCulture)),
                ],
            });
        }

        // Retro: who looked back at the runs.
        var retros = _retros.Retros.Where(r => ProjectPaths.Same(r.ProjectPath, project.Path)).ToList();
        foreach (var group in retros.GroupBy(r => (r.Started.Agent, Model: r.Finished?.Model ?? r.Started.Model ?? "default")))
        {
            var (agent, model) = group.Key;
            var recent = group.Where(r => r.StartedAt >= since).ToList();
            var proposals = recent.Where(r => r.Finished is not null).SelectMany(r => r.Finished!.Proposals.Select(p => (r, p))).ToList();
            rows.Add(new AgentRowViewModel
            {
                Key = $"retro|{agent}|{model}",
                Role = "retro",
                AgentModel = $"{agent} · {model}",
                Uses = "when you ask",
                Reads = "runs · checks · reviews · read-only",
                AcceptFirst = proposals.Count == 0 ? "—" : Percent(proposals.Count(x => x.r.Decisions.TryGetValue(x.p.Id, out var d) && d.Accepted), proposals.Count),
                AverageCost = Average(recent.Select(r => (r.Finished?.CostUsd, r.Finished?.Tokens ?? 0))),
                TodayCost = Sum(group.Where(r => DateOnly.FromDateTime(r.StartedAt.ToLocalTime().DateTime) == today).Select(r => (r.Finished?.CostUsd, r.Finished?.Tokens ?? 0))),
                Now = group.Any(r => r.IsRunning) ? "running" : "idle",
                IsWorking = group.Any(r => r.IsRunning),
                Profile =
                [
                    new("Tool", ToolName(agent)),
                    new("Model", model),
                    new("Proposes", "at most three changes, each with evidence"),
                ],
                Allowed =
                [
                    new("Read the runs and their evidence", ""),
                    new("Change instructions or settings", "", false, "proposes; you approve"),
                ],
                InstructionsTitle = ProjectInstructions.RelativePath,
                InstructionsText = instructionsText,
                InstructionsFooter = instructionsFooter,
                Weeks = [],
                WeeksLegend = "",
                Record =
                [
                    new("retros", recent.Count.ToString(CultureInfo.InvariantCulture)),
                    new("proposals", proposals.Count.ToString(CultureInfo.InvariantCulture)),
                    new("accepted", proposals.Count(x => x.r.Decisions.TryGetValue(x.p.Id, out var d) && d.Accepted).ToString(CultureInfo.InvariantCulture)),
                ],
            });
        }

        AgentRows.Clear();
        foreach (var row in rows)
        {
            AgentRows.Add(row);
        }

        _expandedAgentKey = rows.Any(r => r.Key == _expandedAgentKey) ? _expandedAgentKey : rows.FirstOrDefault()?.Key;
        foreach (var row in rows)
        {
            row.IsExpanded = row.Key == _expandedAgentKey;
        }
    }

    /// <summary>Failure causes the project's retros gave to these runs.</summary>
    private List<string> CausesOf(string projectPath, IReadOnlyCollection<RunSummary> runs)
    {
        var ids = runs.Select(r => r.RunId).ToHashSet();
        return _retros.Retros.Where(r => ProjectPaths.Same(r.ProjectPath, projectPath) && r.Finished is not null)
            .SelectMany(r => r.Finished!.Causes).Where(c => ids.Contains(c.RunId)).Select(c => Snake(c.Cause)).ToList();
    }

    /// <summary>The last five weeks, oldest first; the week with the most send-backs is red.</summary>
    private static IReadOnlyList<WeekBarViewModel> WeeksOf(IReadOnlyCollection<RunSummary> runs, DateTimeOffset now)
    {
        var weeks = Enumerable.Range(0, 5).Select(i =>
        {
            var end = now.AddDays(-7 * (4 - i));
            var inWeek = runs.Where(r => r.StartedAt > end.AddDays(-7) && r.StartedAt <= end).ToList();
            return (Count: inWeek.Count, SentBack: inWeek.Count(r => r.Decision?.Decision == TicketDecision.SentBack));
        }).ToList();
        var max = Math.Max(1, weeks.Max(w => w.Count));
        var worst = weeks.Max(w => w.SentBack);
        return weeks.Select(w => new WeekBarViewModel(
            Math.Max(2, 70.0 * w.Count / max),
            worst > 0 && w.SentBack == worst,
            $"{w.Count} runs, {w.SentBack} sent back")).ToList();
    }

    private static string ToolName(string agent) => agent switch
    {
        AgentNames.ClaudeCode => "Claude Code (headless)",
        AgentNames.Cursor => "Cursor CLI (agent)",
        _ => agent,
    };

    private static string Percent(int part, int whole) => (100.0 * part / whole).ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>Average per run: USD when reported, otherwise tokens.</summary>
    private static string Average(IEnumerable<(decimal? Cost, long Tokens)> items)
    {
        var list = items.ToList();
        var costs = list.Where(i => i.Cost is not null).Select(i => i.Cost!.Value).ToList();
        if (costs.Count > 0)
        {
            return costs.Average().ToString("0.00", CultureInfo.InvariantCulture);
        }

        var tokens = list.Where(i => i.Tokens > 0).Select(i => i.Tokens).ToList();
        return tokens.Count > 0 ? (tokens.Average() / 1000).ToString("0", CultureInfo.InvariantCulture) + "k tok" : "—";
    }

    private static string Sum(IEnumerable<(decimal? Cost, long Tokens)> items)
    {
        var list = items.ToList();
        if (list.Count == 0)
        {
            return "—";
        }

        var cost = list.Sum(i => i.Cost ?? 0);
        var tokens = list.Where(i => i.Cost is null).Sum(i => i.Tokens);
        return cost > 0 || tokens == 0 ? cost.ToString("0.00", CultureInfo.InvariantCulture) : (tokens / 1000.0).ToString("0", CultureInfo.InvariantCulture) + "k tok";
    }
}
