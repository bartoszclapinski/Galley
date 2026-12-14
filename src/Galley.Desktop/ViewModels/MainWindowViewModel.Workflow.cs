using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Projects;
using Galley.Core.Review;

namespace Galley.Desktop.ViewModels;

/// <summary>How a role takes part in a stage (prototype: decides / proposes / does / only if…).</summary>
public enum RoleKind
{
    Decides,
    Proposes,
    Does,
    OnlyIf,
}

/// <summary>A role's part in one stage, shown as a chip in the responsibility table.</summary>
public sealed record RoleCellViewModel(string Label, RoleKind Kind, bool Selected)
{
    public bool Has => Label.Length > 0;
    public bool IsDecides => Kind == RoleKind.Decides;
    public bool IsProposes => Kind == RoleKind.Proposes;
    public bool IsDoes => Kind == RoleKind.Does;
    public bool IsOnlyIf => Kind == RoleKind.OnlyIf;
}

/// <summary>One stage of the process (prototype: Plan · Assign · Cook · Self-check · The Pass · Judge · Merge · Debrief).</summary>
public sealed record StageViewModel(string Id, string N, string Name, string When, string What, string Why, string Gate, IReadOnlyDictionary<string, (string Label, RoleKind Kind)> Roles)
{
    public bool Selected { get; init; }
}

/// <summary>A lane of the table: who takes part, and what it does in each stage.</summary>
public sealed record LaneViewModel(string Name, string Sub, string Color, IReadOnlyList<RoleCellViewModel> Cells);

/// <summary>An agent role on the project (prototype: STATIONS ON project).</summary>
public sealed record AgentRoleViewModel(string Name, string Model, string Role, string Rule, string Color);

/// <summary>A rule the owner can change (prototype: YOUR RULES · change who decides).</summary>
public sealed partial class RuleViewModel(string label, string description, bool on, bool locked, Func<bool, Task>? set) : ObservableObject
{
    public string Label { get; } = label;
    public string Description { get; } = description;
    public bool Locked { get; } = locked;
    public bool CanChange => !Locked;

    [ObservableProperty] public partial bool On { get; set; } = on;

    [RelayCommand]
    private async Task Toggle()
    {
        if (Locked || set is null)
        {
            return;
        }

        On = !On;
        await set(On);
    }
}

/// <summary>
/// The Workflow screen (prototype: "How {project} runs"): the flow with swimlanes, the responsibility table,
/// the selected stage, the agents on the project and the owner's rules. It describes how Galley really works,
/// with live counts and the confirmation settings from projects.json.
/// </summary>
public sealed partial class MainWindowViewModel
{
    public static readonly (string Key, string Name, string Sub, string Color)[] WorkflowLanes =
    [
        ("you", "You", "the developer", "#17191C"),
        ("assistant", "Assistant", "talks, asks for actions", "#D15D4D"),
        ("agents", "Agents", "work in worktrees", "#418AD1"),
        ("reviewer", "Reviewer", "another model", "#C8942D"),
        ("galley", "Galley", "automatic", "#9AA0A8"),
    ];

    [ObservableProperty] public partial string SelectedStageId { get; set; } = "review";

    public ObservableCollection<StageViewModel> Stages { get; } = [];
    public ObservableCollection<LaneViewModel> Lanes { get; } = [];
    public ObservableCollection<AgentRoleViewModel> AgentRoles { get; } = [];
    public ObservableCollection<RuleViewModel> Rules { get; } = [];

    public StageViewModel? SelectedStage => Stages.FirstOrDefault(s => s.Id == SelectedStageId);

    /// <summary>The round limit, set here too: it is where the Assistant's own send backs end (the same setting as on the Usage screen).</summary>
    public LimitViewModel? RoundLimitSetting => LimitSettings.FirstOrDefault(l => l.Title == RoundLimitTitle);

    private const string RoundLimitTitle = "Rounds per ticket";

    /// <summary>Live counts for the flow's badges: running, waiting for you, retro proposals to decide.</summary>
    public int FlowRunning => SelectedProject?.Running ?? 0;
    public int FlowNeedsYou => SelectedProject?.TicketsNeedingYou ?? 0;
    public int FlowProposals => SelectedProject is { } p ? _retros.Latest(p.Path) is { Finished.Proposals: { } proposals } retro ? proposals.Count(x => !retro.Decisions.ContainsKey(x.Id)) : 0 : 0;

    [ObservableProperty] public partial bool FlowFit { get; set; } = true;

    [RelayCommand]
    private void SelectStage(string? id)
    {
        if (id is not null)
        {
            SelectedStageId = id;
        }
    }

    public string FlowHint => FlowFit
        ? "Whole diagram scaled to the window. Switch to 100% for full-size text."
        : "Scroll sideways with the scrollbar or Shift + wheel.";

    public Avalonia.Controls.Primitives.ScrollBarVisibility FlowScroll => FlowFit
        ? Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        : Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;

    partial void OnFlowFitChanged(bool value)
    {
        OnPropertyChanged(nameof(FlowHint));
        OnPropertyChanged(nameof(FlowScroll));
    }

    [RelayCommand] private void FlowFitOn() => FlowFit = true;
    [RelayCommand] private void FlowFitOff() => FlowFit = false;

    partial void OnSelectedStageIdChanged(string value) => RefreshWorkflow();

    partial void OnScreenChanged(ProjectScreen value)
    {
        RefreshWorkflow();
        RefreshRetro();
        _agentsKey = null;
        RefreshAgentsIfChanged();
        _usageKey = null;
        RefreshUsageIfChanged();
    }

    private void RefreshWorkflow()
    {
        if (!IsWorkflow || SelectedProject is not { } project)
        {
            return;
        }

        var c = _config.Confirm;
        var d = _config.Delegate;
        var goal = _plans.Goal(project.Path) is not null;
        var stages = new List<StageViewModel>
        {
            Stage("plan", "Plan", "Before any work",
                "You write or approve tickets, each with an intent: 3–6 checkable lines. The Assistant drafts tickets from your words, or proposes a whole plan: the tickets, their order, who does each and for how much.",
                "The intent is what every later check compares against.",
                goal
                    ? "This project has a goal: the manager's plans inside it are approved and started without you. A plan that asks for new commands for agents, or does not fit what is left of the goal's budget, waits for you."
                    : "A plan starts when you approve it, and approving it allows the commands it names. With a goal for the project, approved once with a budget, the next plans need no approval.",
                goal ? ("you", "approved the goal", RoleKind.Decides) : ("you", "approves the plan", RoleKind.Decides),
                goal ? ("assistant", "plans inside the goal", RoleKind.Decides) : ("assistant", "drafts tickets, plans", RoleKind.Proposes)),
            Stage("assign", "Assign", "Ticket is ready",
                "You pick the agent and model for the author and the reviewer; the project's defaults are filled in. In a plan each ticket has them already, and Galley starts the tickets itself, in the plan's order.",
                "You keep control over who touches what without doing the matching yourself.",
                (d.StartRun ? "A run starts on your click, or when the Assistant asks for it: you delegated starting runs." : "Every run starts on your click or your approval of the Assistant's request.")
                    + " A plan's tickets start without a click, within the plan's budget, the day's budget and the agents' usage limits.",
                ("you", "starts the run", RoleKind.Decides), d.StartRun ? ("assistant", "starts runs too", RoleKind.Decides) : ("assistant", "suggests, asks", RoleKind.Proposes),
                ("galley", "starts plan tickets", RoleKind.Does)),
            Stage("run", "Run", "In its own worktree",
                "The agent plans, edits and runs allowed commands in its own git worktree and branch. Several run in parallel; Galley watches overlaps, budget and time.",
                "Isolation means parallel runs cannot break each other or the base branch.",
                "Only allowed shell commands; Claude cannot touch files outside its worktree; Cursor is stopped at the first try. Budget or time limit per run.",
                ("agents", "do the work", RoleKind.Does), ("galley", "watches overlaps, budget", RoleKind.Does)),
            Stage("self", "Self-check", "Before handing in",
                "The agent lists each intent line as met, partly met or missed, and how it checked it.",
                "Catches misses cheaply, and becomes evidence for the retro.",
                "Part of every run's report.",
                ("agents", "check own work", RoleKind.Does)),
            Stage("review", "Review", "Automatic",
                $"Galley runs the project's check{(project.Config?.Check is { } check ? $" ({check})" : "")} in the worktree. A reviewer on another model, with read-only tools, judges each intent line and lists findings.",
                "A second model catches what the author cannot see.",
                "A failing check turns Merge into Merge anyway, which always asks you.",
                ("reviewer", "reviews vs intent", RoleKind.Proposes), ("galley", "runs the check", RoleKind.Does)),
            Stage("decide", "Decide", "After review",
                "You open a pull request, send the work back with a note, or drop it. You see intent, checks and review side by side.",
                "Nothing reaches the base branch without your decision.",
                $"{(c.OpenPr ? "Opening a pull request asks first. " : "")}{(c.SendBack ? "Sending back asks first. " : "")}{(c.Drop ? "Dropping asks first." : "Dropping does not ask.")}".Trim(),
                ("you", "open PR / back / drop", RoleKind.Decides),
                d.SendBack || d.OpenPr
                    ? ("assistant", string.Join(" / ", new[] { d.OpenPr ? "opens PR" : null, d.SendBack ? $"sends back to round {Galley.Core.Assistant.Delegation.RoundCap(_config)}" : null }.Where(s => s is not null)), RoleKind.Decides)
                    : ("assistant", "can ask for these", RoleKind.Proposes)),
            Stage("merge", "Merge", "After the pull request",
                "Galley merges the pull request on GitHub when you click Merge. It warns which tickets will conflict, suggests the order, and updates a ticket with the base on your click.",
                "Parallel work lands cleanly in a sensible order.",
                d.Merge
                    ? "You delegated merging: the Assistant merges a pull request that was reviewed with no open finding, whose checks passed and that does not conflict or touch protected files. "
                        + (d.MergeUnchecked ? "Work that nothing could check is merged on a clean review alone. " : "Work that nothing checked needs your click. ") + "Anything else needs your click."
                    : "Merging needs your click, or your approval of the Assistant's request.",
                ("you", "clicks Merge", RoleKind.Decides),
                d.Merge ? ("assistant", "merges what is clean", RoleKind.Decides) : ("assistant", "suggests the order", RoleKind.Proposes),
                ("galley", "merges, tests overlaps", RoleKind.Does)),
            Stage("retro", "Retro", d.Retro ? "After each plan" : "When you ask",
                "A retro reads the recent runs, names a cause for each failure and proposes at most three changes to instructions, settings or process, each with evidence.",
                d.Retro ? "The lab improves from its own runs; what could weaken a guard still needs your consent." : "The lab improves over time, but only with your consent.",
                d.Retro
                    ? "The lab reviews itself: with evidence from two runs or more, an instruction change becomes a ticket that is started at once (you merge it), and the agent or model is changed. Permissions, budgets, limits, the reviewer and commands wait for you."
                    : "Every change needs your approval; instruction changes can be tried on earlier tickets first.",
                d.Retro ? ("you", "approves the rest", RoleKind.Decides) : ("you", "approves each", RoleKind.Decides),
                ("agents", "propose with evidence", RoleKind.Proposes),
                d.Retro ? ("galley", "starts it, applies the safe", RoleKind.Does) : ("galley", "evaluates on request", RoleKind.OnlyIf)),
        };

        Stages.Clear();
        foreach (var stage in stages)
        {
            Stages.Add(stage with { Selected = stage.Id == SelectedStageId });
        }

        Lanes.Clear();
        foreach (var (key, name, sub, color) in WorkflowLanes)
        {
            Lanes.Add(new LaneViewModel(name, sub, color, stages.Select(s => s.Roles.TryGetValue(key, out var role)
                ? new RoleCellViewModel(role.Label, role.Kind, s.Id == SelectedStageId)
                : new RoleCellViewModel("", RoleKind.Does, s.Id == SelectedStageId)).ToList()));
        }

        var config = project.Config;
        var author = (config?.Agent ?? AgentNames.ClaudeCode, config?.Model ?? "default model");
        var reviewAgent = config?.ReviewAgent ?? AgentNames.ClaudeCode;
        var reviewModel = IntentReview.ReviewerModel(config?.Model, config?.ReviewModel, reviewAgent) ?? "off";
        AgentRoles.Clear();
        AgentRoles.Add(new("Author", $"{author.Item1} · {author.Item2}", "does the tickets", config?.Allow.Count > 0 ? "may run: " + string.Join(", ", config.Allow) : "may only edit files in its worktree", "#418AD1"));
        AgentRoles.Add(new("Reviewer", $"{reviewAgent} · {reviewModel}", "reviews vs intent, read-only", "a different model than the author", "#C8942D"));
        AgentRoles.Add(new("Profile", _config.FindProfile(config?.Profile)?.Name ?? "none", "how a ticket's first round is done", "its agent, model, budget and instruction; a run can still be given another", "#418AD1"));
        AgentRoles.Add(new("Setup", config?.Setup ?? "none", "prepares a new worktree", config?.Setup is null ? "none set (e.g. npm ci); a plan can name it" : "a failed setup stops the run before the agent", "#9AA0A8"));
        AgentRoles.Add(new("Check", config?.Check ?? "none", "runs after every run", config?.Check is null ? "none set: nothing checks the work but the reviewer" : "a failing check needs Merge anyway", "#9AA0A8"));
        AgentRoles.Add(new("Assistant", $"{AssistantAgent} · {(string.IsNullOrWhiteSpace(AssistantModel) ? AssistantModelPick.DefaultText : AssistantModel.Trim())}", "talks, asks for actions", "only Galley's tools; " + AssistantModeText, "#D15D4D"));
        AgentRoles.Add(new("Retro", $"{AgentNames.ClaudeCode} · {DefaultRetroModel(AgentNames.ClaudeCode)}", "proposes changes", d.Retro ? "read-only; runs after each plan, and what cannot weaken a guard is applied" : "read-only; you approve each change", "#418AD1"));

        Rules.Clear();
        Rules.Add(new RuleViewModel("Ask before opening a pull request", "Pushing the branch and opening a PR on GitHub", c.OpenPr, false, on => SaveConfirm(x => x with { OpenPr = on })));
        Rules.Add(new RuleViewModel("Ask before sending back", "A new round costs a run", c.SendBack, false, on => SaveConfirm(x => x with { SendBack = on })));
        Rules.Add(new RuleViewModel("Ask before dropping", "Closes the pull request; the branch is kept", c.Drop, false, on => SaveConfirm(x => x with { Drop = on })));
        Rules.Add(new RuleViewModel("Ask again before merging", "A second question after you click Merge", c.Merge, false, on => SaveConfirm(x => x with { Merge = on })));
        // What the Assistant does without asking. All off by default; each wake and each round costs money.
        Rules.Add(new RuleViewModel("Assistant as manager", "Galley wakes it when a run finishes or fails, and it decides the next step. Each wake is a paid answer; only while the app is open", d.Wake, false, on => SaveDelegate(x => x with { Wake = on })));
        Rules.Add(new RuleViewModel("Assistant starts runs itself", "Without your approval; today's budget still holds", d.StartRun, false, on => SaveDelegate(x => x with { StartRun = on })));
        Rules.Add(new RuleViewModel("Assistant sends work back itself", $"Up to round {Galley.Core.Assistant.Delegation.RoundCap(_config)} (your round limit, or 3 when none is set); past it you decide", d.SendBack, false, on => SaveDelegate(x => x with { SendBack = on })));
        Rules.Add(new RuleViewModel("Assistant opens pull requests itself", "Pushes the branch and opens the PR", d.OpenPr, false, on => SaveDelegate(x => x with { OpenPr = on })));
        Rules.Add(new RuleViewModel("Assistant merges pull requests itself", "Only reviewed work with no open finding, passing checks and no conflict; anything else waits for your click", d.Merge, false, on => SaveDelegate(x => x with { Merge = on })));
        Rules.Add(new RuleViewModel("…also work that nothing could check", "With the switch above: a ticket with no check command and no checks on GitHub (documentation, a new project before its skeleton) is merged on a clean review alone. A check that failed is never merged", d.MergeUnchecked, false, on => SaveDelegate(x => x with { MergeUnchecked = on })));
        Rules.Add(new RuleViewModel("The lab reviews itself after each plan", "A retro starts by itself when a plan is finished (a paid run; an instruction change is also tried on earlier tickets, which repeats their runs). What it proposes with evidence from two runs or more is applied without you where no guard gets weaker: instruction changes become a ticket that is started at once (its merge stays yours), and the agent or model of the project is changed. Permissions, budgets, limits, the reviewer and commands always wait for you on the Retro screen", d.Retro, false, on => SaveDelegate(x => x with { Retro = on })));
        Rules.Add(new RuleViewModel("Assistant adds tickets itself", "To the backlog, without showing you the text first", d.DraftTicket, false, on => SaveDelegate(x => x with { DraftTicket = on })));
        Rules.Add(new RuleViewModel("Assistant stops runs itself", "The work so far is committed", d.StopRun, false, on => SaveDelegate(x => x with { StopRun = on })));
        Rules.Add(new RuleViewModel("Always yours", "Dropping, deleting, new permissions, limits, merging despite a problem — never delegated", true, true, null));

        foreach (var name in (string[])[nameof(SelectedStage), nameof(FlowRunning), nameof(FlowNeedsYou), nameof(FlowProposals), nameof(RoundLimitSetting)])
        {
            OnPropertyChanged(name);
        }
    }

    private async Task SaveConfirm(Func<ConfirmSettings, ConfirmSettings> change)
    {
        var config = await GalleyConfig.LoadAsync(_configPath);
        config = config with { Confirm = change(config.Confirm) };
        await config.SaveAsync(_configPath);
        _config = config;
        StatusText = "Rules saved to projects.json.";
        RefreshWorkflow();
    }

    private static StageViewModel Stage(string id, string name, string when, string what, string why, string gate, params (string Lane, string Label, RoleKind Kind)[] roles)
    {
        var n = (Array.IndexOf(StageOrder, id) + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
        return new StageViewModel(id, n, name, when, what, why, gate, roles.ToDictionary(r => r.Lane, r => (r.Label, r.Kind)));
    }

    private static readonly string[] StageOrder = ["plan", "assign", "run", "self", "review", "decide", "merge", "retro"];
}
