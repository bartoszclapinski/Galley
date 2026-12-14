using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>A usage limit bar in the header.</summary>
public sealed record LimitBarViewModel(string Label, double Fraction, string Percent, string Resets)
{
    public bool IsHigh => Fraction >= 0.8;
}

/// <summary>
/// The dashboard. Polls the event log, replays new events through <see cref="RunsProjection"/>,
/// reloads projects and their ticket files, and derives every view from that. It keeps no state
/// of its own that the log and the files do not have.
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject
{
    private static readonly TimeSpan BacklogReloadInterval = TimeSpan.FromSeconds(2);

    private readonly IEventLog _eventLog;
    private readonly string _configPath;
    private readonly Func<RunSummary, bool> _isHostAlive;
    private readonly Func<string, Task<IReadOnlyList<TicketFile>>> _loadTickets;
    private readonly Func<DateTimeOffset> _now;
    private readonly IRunLauncher _launcher;
    private decimal _costTodayUsd;

    private readonly RunsProjection _projection = new();
    private readonly Dictionary<string, RunItemViewModel> _items = [];
    private readonly Dictionary<string, List<EventLineViewModel>> _lines = [];
    private GalleyConfig _config = new();
    private string? _unknownKeysSaid;
    private DateTimeOffset _lastBacklogLoad = DateTimeOffset.MinValue;
    private bool _refreshing;
    private bool _rebuildingRows;
    private string? _selectedRowKey;

    /// <summary>Whether the process that started a retro or an evaluation still lives (runs have <see cref="_isHostAlive"/>).</summary>
    private readonly Func<int?, DateTimeOffset, bool> _isProcessAlive;

    public MainWindowViewModel(
        IEventLog eventLog,
        string eventLogPath,
        string configPath,
        Func<RunSummary, bool>? isHostAlive = null,
        Func<string, Task<IReadOnlyList<TicketFile>>>? loadTickets = null,
        Func<DateTimeOffset>? now = null,
        IRunLauncher? launcher = null,
        IPullRequests? pullRequests = null,
        Action<string>? openUrl = null,
        Galley.Speech.IVoice? voice = null,
        Func<int?, DateTimeOffset, bool>? isProcessAlive = null,
        Action<string, string>? openWith = null)
    {
        _openWith = openWith ?? StartEditor;
        _isProcessAlive = isProcessAlive ?? HostProcess.IsAlive;
        _voice = voice;
        _launcher = launcher ?? new ProcessRunLauncher();
        _pullRequests = pullRequests ?? new GitHubPullRequests();
        _review = new ReviewActions(eventLog, _pullRequests, run => ReadBranchHead is { } read ? read(run) : DefaultBranchHeadAsync(run));
        _openUrl = openUrl ?? (url => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }));
        _eventLog = eventLog;
        _configPath = configPath;
        _isHostAlive = isHostAlive ?? HostProcess.IsAlive;
        _loadTickets = loadTickets ?? (path => TicketStore.LoadAsync(path));
        _now = now ?? (() => DateTimeOffset.Now);
        EventLogPath = eventLogPath;
    }

    public string EventLogPath { get; }

    // ── Navigation ────────────────────────────────────────────────────────────

    public ObservableCollection<ProjectViewModel> Projects { get; } = [];

    /// <summary>Null means the "All projects" overview.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllProjects), nameof(IsProjectView), nameof(IsWorkflow), nameof(IsRetroScreen), nameof(IsRunDetail), nameof(IsAgentsScreen), nameof(IsUsageScreen))]
    public partial ProjectViewModel? SelectedProject { get; set; }

    public bool IsAllProjects => SelectedProject is null;
    public bool IsProjectView => SelectedProject is not null && Screen == ProjectScreen.Runs;

    /// <summary>Tickets waiting for the owner, across all projects.</summary>
    public ObservableCollection<PlanRowViewModel> NeedsYouRows { get; } = [];

    // ── Selected ticket ───────────────────────────────────────────────────────

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTicket), nameof(TicketIntent), nameof(HasIntent), nameof(TicketSource), nameof(ShowTicket))]
    public partial PlanRowViewModel? SelectedRow { get; set; }

    public bool HasTicket => SelectedRow is { IsTicket: true };

    public bool ShowTicket => HasTicket;
    public IReadOnlyList<IntentLineViewModel> TicketIntent => IntentLineViewModel.Of(SelectedRow?.Item);
    public bool HasIntent => TicketIntent.Count > 0;
    public string TicketSource => SelectedRow?.Item?.SourcePath ?? "ticket file not found; known from its runs";

    public ObservableCollection<RunItemViewModel> TicketRuns { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRun))]
    public partial RunItemViewModel? SelectedRun { get; set; }

    public bool HasRun => SelectedRun is not null;

    public ObservableCollection<EventLineViewModel> Lines { get; } = [];

    // ── Start and stop ────────────────────────────────────────────────────────

    /// <summary>The agents to choose from for a run and for its reviewer.</summary>
    public IReadOnlyList<string> AgentChoices => AgentNames.All;

    /// <summary>The agent for the next run. Prefilled from the project.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason), nameof(BudgetApplies))]
    public partial string StartAgent { get; set; } = AgentNames.ClaudeCode;

    /// <summary>The reviewer's agent for the next run. Prefilled from the project.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason), nameof(ReviewModelPlaceholder))]
    public partial string StartReviewAgent { get; set; } = AgentNames.ClaudeCode;

    /// <summary>The USD budget field matters only for agents that report cost; Cursor runs are limited by time.</summary>
    public bool BudgetApplies => AgentNames.ReportsCost(StartAgent);

    /// <summary>The name for the next run's branch; empty = named by the project's pattern (shown as the placeholder).</summary>
    [ObservableProperty] public partial string StartBranch { get; set; } = "";

    /// <summary>The branch name the selected ticket gets when the owner names none.</summary>
    public string StartBranchPlaceholder => SelectedRow?.Item is { } item
        ? Galley.Core.Git.BranchNames.FromPattern(SelectedProject?.Config?.BranchPattern, item.TicketId, item.Title)
        : "";

    /// <summary>Model for the next run; empty = the agent's default. Prefilled from the project.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason), nameof(ReviewModelPlaceholder))]
    public partial string StartModel { get; set; } = "";

    /// <summary>
    /// The reviewer's model for the next run, or "off". Empty = automatic: a different model than the
    /// author's (shown as the placeholder). Prefilled from the project.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason))]
    public partial string StartReviewModel { get; set; } = "";

    public string ReviewModelPlaceholder => "auto: " + IntentReview.ReviewerModel(Trimmed(StartModel), null, StartReviewAgent);

    /// <summary>What the reviewer will actually run on; always passed explicitly, so what the field shows is what runs.</summary>
    private string? ReviewModelForLaunch => IntentReview.ReviewerModel(Trimmed(StartModel), Trimmed(StartReviewModel), StartReviewAgent) ?? IntentReview.Off;

    /// <summary>The next run spends USD: its agent or its reviewer reports cost (Cursor does not; it uses the plan).</summary>
    private bool SpendsUsd => AgentNames.ReportsCost(StartAgent)
        || (ReviewModelForLaunch != IntentReview.Off && AgentNames.ReportsCost(StartReviewAgent));

    private static string KnownAgent(string? name) => name is not null && AgentNames.All.Contains(name) ? name : AgentNames.ClaudeCode;

    private static string? Trimmed(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Spending limit for the next run, in USD; counts only while <see cref="HasStartBudget"/> is ticked. Prefilled from the owner's settings.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason))]
    public partial string StartBudget { get; set; } = "";

    /// <summary>
    /// The tick at the budget field: the next run gets an amount of its own. Off unless the owner set a budget for
    /// the project or per run: the run then takes what is left of the day, and without a daily budget nothing limits it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(StartBlockedReason))]
    public partial bool HasStartBudget { get; set; }

    private bool _prefillingBudget;

    /// <summary>The budget as the rest of the app reads it: what is typed, or "0" (no amount of its own) without the tick.</summary>
    private string RunBudgetText => HasStartBudget ? StartBudget : "0";

    partial void OnStartBudgetChanged(string value)
    {
        if (!_prefillingBudget && !string.IsNullOrWhiteSpace(value))
        {
            HasStartBudget = true; // an amount was typed: it is meant
        }
    }

    partial void OnHasStartBudgetChanged(bool value)
    {
        if (value && string.IsNullOrWhiteSpace(StartBudget))
        {
            StartBudget = "1.00"; // somewhere to start from; the owner types his own
        }
    }

    /// <summary>The budget field as a ticket's selection leaves it: the owner's own setting ticked, else no limit.</summary>
    private void PrefillBudget(decimal? earlier)
    {
        var set = SelectedProject?.Config?.BudgetUsd ?? (_config.RunBudgetUsd > 0 ? _config.RunBudgetUsd : null);
        _prefillingBudget = true;
        // A ticket that ran before keeps the budget its runs had when that was more (a plan may have given it more than usual).
        StartBudget = set is { } amount ? Math.Max(amount, earlier ?? 0).ToString("0.00", CultureInfo.InvariantCulture) : "";
        HasStartBudget = set is not null;
        _prefillingBudget = false;
    }

    /// <summary>Why the selected ticket cannot be started now, or null when it can.</summary>
    public string? StartBlockedReason => SelectedRow?.Item switch
    {
        null => "Select a ticket.",
        { SourcePath: null } => "The ticket file is gone; only its past runs remain.",
        { State: TicketState.Running } => "This ticket is already running.",
        _ when SelectedProject is not { IsRegistered: true } => "Add this repository as a project to run its tickets.",
        { } starting when IsStarting(SelectedProject.Path, starting) => "This ticket is being started.",
        _ when RunBudget(out _) is { } badBudget => badBudget,
        _ => null, // today's budget does not block: work it does not cover waits (see StartHoldNote)
    };

    public bool CanStart => StartBlockedReason is null;

    /// <summary>The selected run can be asked to stop.</summary>
    public bool CanStop => SelectedRun is { IsRunning: true, IsStopping: false };

    /// <summary>Raised after lines were added to the selected run's log (the view scrolls to the end).</summary>
    public event EventHandler? LinesAppended;

    // ── Header ────────────────────────────────────────────────────────────────

    public ObservableCollection<LimitBarViewModel> Limits { get; } = [];

    [ObservableProperty] public partial string CostToday { get; set; } = "$0.00";
    [ObservableProperty] public partial string Budget { get; set; } = "";
    [ObservableProperty] public partial double BudgetFraction { get; set; }
    [ObservableProperty] public partial bool IsOverBudget { get; set; }

    /// <summary>Most of today's budget is spent or held (from 80%): the cost in the top bar turns amber, its tip says what is left.</summary>
    [ObservableProperty] public partial bool IsBudgetLow { get; set; }

    [ObservableProperty] public partial string CostTip { get; set; } = "";

    /// <summary>"$7.50 left of today's $40.00 budget." from 80% of the daily budget on; null before that.</summary>
    private string? _budgetWarning;
    [ObservableProperty] public partial string CostWeek { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "Loading…";

    // ── Commands ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private void ShowAllProjects() => SelectedProject = null;

    /// <summary>Starts the selected ticket in the background; the run shows up through the event log.</summary>
    [RelayCommand]
    private async Task StartRun()
    {
        if (!CanStart || SelectedRow?.Item is not { SourcePath: { } ticketPath } item || SelectedProject?.Config is not { } project)
        {
            return;
        }

        TryRunBudget(out var budget);
        try
        {
            var request =
                new LaunchRequest
                {
                    TicketPath = ticketPath,
                    ProjectPath = SelectedProject.Path,
                    Profile = ProfileForLaunch ?? (project.Profile is null ? null : AgentProfile.None), // "no profile" over the project's default
                    Agent = StartAgent,
                    Model = string.IsNullOrWhiteSpace(StartModel) ? null : StartModel.Trim(),
                    ReviewAgent = StartReviewAgent,
                    ReviewModel = ReviewModelForLaunch,
                    BudgetUsd = budget > 0 ? RunBudgetToLaunch : budget,
                    Allow = project.Allow,
                    Branch = Galley.Core.Git.BranchNames.Clean(StartBranch) is { Length: > 0 } branch ? branch : null,
                };
            if (RunHoldReason is { } hold)
            {
                await HoldAsync(SelectedProject, "run", item.TicketId, item.TicketId, ProcessRunLauncher.BuildArguments(request), PlannedRunUsd, RunBudgetIsOpen, hold);
                return;
            }

            _launcher.Start(request, StartFailed(SelectedProject.Path, item.TicketId));
            MarkStarting(SelectedProject.Path, item);
            OnPropertyChanged(nameof(StartBlockedReason));
            OnPropertyChanged(nameof(CanStart));
            StatusText = $"Starting {item.TicketId}…";
        }
        catch (Exception e)
        {
            StatusText = $"Could not start {item.TicketId}: {e.Message}";
        }
    }

    /// <summary>
    /// Start on a failed or stopped row: a stopped run goes on where it stopped (the same worktree and session, as Resume paused does
    /// for runs a limit stopped); any other ticket is started as its panel would start it, so the row is selected.
    /// </summary>
    [RelayCommand]
    private async Task StartRow(PlanRowViewModel? row)
    {
        if (row is not { CanStartHere: true, Item: { } item } || SelectedProject is not { IsRegistered: true, Config: { } config } project)
        {
            return;
        }

        if (IsStarting(project.Path, item))
        {
            StatusText = $"{item.TicketId} is being started already.";
            return;
        }

        if (row.GoesOnHere)
        {
            var run = item.LatestRun!;
            // The day's budget as for Resume paused: its own amount must fit, or something of the day must be left.
            if ((BudgetRefusal(run.BudgetUsd ?? 0) ?? (run.BudgetUsd is null && AgentNames.ReportsCost(run.Agent) ? NothingLeftToday() : null)) is { } refusal)
            {
                StatusText = $"{item.TicketId} does not go on: {refusal}";
                return;
            }

            GoOn(project, config, item);
            StatusText = $"{item.TicketId} goes on where it stopped…";
            return;
        }

        SelectedRow = row;
        if (StartBlockedReason is { } blocked)
        {
            StatusText = $"{item.TicketId} was not started: {blocked}";
            return;
        }

        await StartRun();
    }

    /// <summary>Stop on a running row, without opening it.</summary>
    [RelayCommand]
    private Task StopRow(PlanRowViewModel? row) => row is { CanStopHere: true } ? StopRowsAsync([row]) : Task.CompletedTask;

    /// <summary>Stop all in the RUNNING group's header: every running ticket of the project on screen.</summary>
    [RelayCommand]
    private Task StopAllRunning() => SelectedProject?.Rows.Where(r => r.CanStopHere).ToList() is { Count: > 0 } rows ? StopRowsAsync(rows) : Task.CompletedTask;

    private async Task StopRowsAsync(IReadOnlyList<PlanRowViewModel> rows)
    {
        foreach (var row in rows)
        {
            await _eventLog.AppendAsync(new StopRequested { RunId = row.Item!.LatestRun!.RunId, RequestedBy = "desktop" });
        }

        StatusText = $"Asked {string.Join(", ", rows.Select(r => r.TicketId))} to stop…";
        await RefreshAsync();
    }

    /// <summary>Asks the selected run to stop. The process running it commits the changes and ends it as stopped.</summary>
    [RelayCommand]
    private async Task StopRun()
    {
        if (SelectedRun is not { IsRunning: true } run)
        {
            return;
        }

        await _eventLog.AppendAsync(new StopRequested { RunId = run.RunId, RequestedBy = "desktop" });
        StatusText = $"Asked {run.TicketId} to stop…";
        await RefreshAsync();
    }

    [RelayCommand]
    private void SelectProject(ProjectViewModel? project) => SelectedProject = project;

    /// <summary>Opens a ticket from the overview: switches to its project and selects it.</summary>
    [RelayCommand]
    private void Open(PlanRowViewModel? row)
    {
        if (row is null || row.IsHeader
            || (Projects.FirstOrDefault(p => row.Item is { } item ? p.Items.Contains(item) : p.Rows.Contains(row))
                ?? Projects.FirstOrDefault(p => p.Name == row.ProjectName)) is not { } project)
        {
            return;
        }

        SelectedProject = project;
        if (row.IsWaitingRow)
        {
            _expandedWaitingKey = row.Key;
            SyncExpanded();
            return;
        }

        _expandedWaitingKey = null;
        _ticketCollapsed = false;
        SelectedRow = project.Rows.FirstOrDefault(r => r.Key == row.Key);
        SyncExpanded();
    }

    /// <summary>Adds a folder as a project (its git repository root), named <paramref name="name"/> when that differs from the folder's name. Returns an error message, or null.</summary>
    public async Task<string?> AddProjectAsync(string folder, string? name = null)
    {
        var (exitCode, root, _) = await GitCli.TryRunAsync(folder, "rev-parse", "--show-toplevel");
        if (exitCode != 0)
        {
            return $"{folder} is not a git repository. Galley runs agents in git worktrees, so a project must be a git repository.";
        }

        var path = ProjectPaths.Normalize(root);
        var named = name is { Length: > 0 } && name != System.IO.Path.GetFileName(path) ? name : null;
        _config = (await GalleyConfig.LoadAsync(_configPath)).WithProject(new ProjectConfig { Path = path, Name = named });
        await _config.SaveAsync(_configPath);
        _lastBacklogLoad = DateTimeOffset.MinValue;
        await RefreshAsync();
        SelectedProject = Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, path));
        return null;
    }

    // ── Refresh ───────────────────────────────────────────────────────────────

    /// <summary>Reads what changed since the last refresh. Safe to call often.</summary>
    public Task RefreshAsync() => _refreshing ? Task.CompletedTask : _refresh = RefreshOnceAsync();

    private Task? _refresh;

    /// <summary>
    /// After an action: a refresh that started before the action ended may have read the log before the action
    /// wrote to it, so it is waited for and another one follows. Only then does what is on screen (and what the
    /// "still pending" checks read) include what the action did. Never called from inside a refresh.
    /// </summary>
    private async Task RefreshAfterActionAsync()
    {
        if (_refreshing && _refresh is { } early)
        {
            await early;
        }

        if (_refreshing && _refresh is { } started)
        {
            await started; // the timer was quicker: this one began after the action
            return;
        }

        await RefreshAsync();
    }

    private async Task RefreshOnceAsync()
    {
        _refreshing = true;
        try
        {
            var appended = false;
            await foreach (var stored in _eventLog.ReadAfterAsync(_projection.LastSequence))
            {
                appended |= Apply(stored);
            }

            if (_now() - _lastBacklogLoad >= BacklogReloadInterval)
            {
                await ReloadBacklogAsync();
            }

            RebuildPlans();
            if (await AdvanceGoalsAsync())
            {
                await foreach (var stored in _eventLog.ReadAfterAsync(_projection.LastSequence))
                {
                    appended |= Apply(stored);
                }

                await ReloadBacklogAsync(); // the tickets of a plan approved under a goal
                RebuildPlans();
            }

            RefreshGoalView();
            if (await AdvanceLabReviewAsync())
            {
                await foreach (var stored in _eventLog.ReadAfterAsync(_projection.LastSequence))
                {
                    appended |= Apply(stored);
                }
            }

            if (await SetDuePlanCommandsAsync())
            {
                await foreach (var stored in _eventLog.ReadAfterAsync(_projection.LastSequence))
                {
                    appended |= Apply(stored);
                }

                await ReloadBacklogAsync(); // the next ticket must start with the new setup and check
                RebuildPlans();
            }

            AdvancePlans();
            if (_planQueue.Count > 0)
            {
                foreach (var change in _planQueue)
                {
                    await _eventLog.AppendAsync(change);
                }

                _planQueue.Clear();
                await foreach (var stored in _eventLog.ReadAfterAsync(_projection.LastSequence))
                {
                    appended |= Apply(stored);
                }
            }

            if (ProjectPick is null)
            {
                // The picker always names a project, as in the prototype, without leaving the current screen.
                _pickingQuietly = true;
                ProjectPick = Projects.FirstOrDefault(p => p.IsRegistered);
                _pickingQuietly = false;
            }
            ApplyOverlaps();
            ApplyHeld();
            _ = ScanOverlapsAsync();
            RefreshHeader();
            SyncTicketRuns();
            await SyncPullRequestsAsync();
            await LoadChangesAsync();
            DropStaleQuestion();
            NotifyReview();
            NotifyPaused();
            RefreshRetro();
            RefreshEvaluation();
            RefreshAssistant();
            await CarryOutDelegatedAsync();
            await WakeManagerAsync();
            await CheckGoalClaimsAsync();
            AnnounceLabStops();
            OnPropertyChanged(nameof(AssistantButtonText));
            NotifyOverview();
            OnPropertyChanged(nameof(StartBlockedReason));
            OnPropertyChanged(nameof(DailyBudgetPlaceholder));
            OnPropertyChanged(nameof(CanStart));
            OnPropertyChanged(nameof(CanStop));

            if (Screen == ProjectScreen.RunDetail)
            {
                NotifyRunDetail();
            }

            RefreshAgentsIfChanged();
            RefreshUsageIfChanged();
            RefreshModelPicks();
            _ = LoadCursorModelsAsync();
            NotifyUpdate();
            _ = CheckForUpdateAsync();

            foreach (var item in _items.Values)
            {
                item.Tick();
            }

            var running = _projection.Runs.Count(r => r.Status == RunStatus.Running && _isHostAlive(r));
            var registered = Projects.Count(p => p.IsRegistered);
            StatusText = $"{registered} project{(registered == 1 ? "" : "s")} · {running} running · updated {_now():HH:mm:ss}"
                + (_projection.UnknownEvents is > 0 and var unknown ? $" · {unknown} event{(unknown == 1 ? "" : "s")} from a newer Galley skipped (update the app)" : "");

            if (appended)
            {
                LinesAppended?.Invoke(this, EventArgs.Empty);
                NotifyRunDetail();
            }
        }
        catch (Exception e)
        {
            StatusText = $"Cannot refresh: {e.Message}";
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task ReloadBacklogAsync()
    {
        _lastBacklogLoad = _now();
        _config = await GalleyConfig.LoadAsync(_configPath);
        if (_config.UnknownKeyNote is { } unknownKeys && unknownKeys != _unknownKeysSaid)
        {
            _unknownKeysSaid = unknownKeys; // once per set of keys: a mistyped key is a setting that is not set
            ReportProblem(unknownKeys);
        }
        LoadAssistantWidth();
        LoadZoom();
        LoadColumns();
        SyncLimits();
        SyncProfiles();
        OnPropertyChanged(nameof(AssistantModeText));
        SyncProjects();
        foreach (var project in Projects.Where(p => p.IsRegistered))
        {
            project.TicketFiles = await _loadTickets(project.Path);
        }
    }

    /// <summary>Registered projects first (config order), then repositories known only from runs.</summary>
    private void SyncProjects()
    {
        var wanted = _config.Projects
            .Select(c => (Path: ProjectPaths.Normalize(c.Path), Config: (ProjectConfig?)c))
            .ToList();
        foreach (var run in _projection.Runs.OrderByDescending(r => r.StartedAt))
        {
            var path = ProjectPaths.Normalize(run.RepositoryRoot ?? run.WorkingDirectory);
            if (!wanted.Any(w => ProjectPaths.Same(w.Path, path)))
            {
                wanted.Add((path, null));
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            var (path, config) = wanted[i];
            var existing = Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, path));
            if (existing is null)
            {
                Projects.Insert(i, new ProjectViewModel(path, config));
                continue;
            }

            if (existing.Config != config)
            {
                existing.SetConfig(config);
            }

            var index = Projects.IndexOf(existing);
            if (index != i)
            {
                Projects.Move(index, i);
            }
        }

        while (Projects.Count > wanted.Count)
        {
            var removed = Projects[^1];
            Projects.RemoveAt(Projects.Count - 1);
            if (SelectedProject == removed)
            {
                SelectedProject = null;
            }
        }
    }

    private void RebuildPlans()
    {
        SyncProjects();
        var zone = TimeZoneInfo.Local;
        var now = _now();

        _rebuildingRows = true;
        try
        {
            foreach (var project in Projects)
            {
                var runs = _projection.Runs.Where(r => Plan.BelongsTo(r, project.Path)).ToList();
                project.SetPlan(Plan.Build(project.TicketFiles, runs, _isHostAlive), CostSummary.Of(runs, now, zone, _retros.Retros
                        .Where(r => r.Finished?.CostUsd is not null && ProjectPaths.Same(r.ProjectPath, project.Path))
                        .Select(r => (r.StartedAt, r.Finished!.CostUsd!.Value)), _isHostAlive).TodayUsd,
                    WaitingRows(project));
                project.SetCard(now, _config.DailyBudgetUsd);
            }
        }
        finally
        {
            _rebuildingRows = false;
        }

        // Keep the selected ticket selected across rebuilds; otherwise pick the first ticket.
        var rows = SelectedProject?.Rows;
        var keep = rows?.FirstOrDefault(r => r.Key == _selectedRowKey) ?? rows?.FirstOrDefault(r => r.IsTicket);
        if (SelectedRow != keep)
        {
            SelectedRow = keep;
        }

        SyncExpanded();

        NeedsYouRows.Clear();
        foreach (var project in Projects)
        {
            foreach (var waiting in project.Rows.Where(r => r.IsWaitingRow))
            {
                NeedsYouRows.Add(waiting);
            }

            foreach (var item in project.Items.Where(i => i.State is TicketState.NeedsYou or TicketState.InReview).OrderByDescending(i => i.LatestRun?.FinishedAt))
            {
                NeedsYouRows.Add(PlanRowViewModel.ForTicket(item, project.Name));
            }
        }
    }

    private void RefreshHeader()
    {
        var costs = CostSummary.Of(_projection.Runs, _now(), TimeZoneInfo.Local, CostSummary.Other(_retros, _assistant), _isHostAlive);
        var budget = _config.DailyBudgetUsd;
        _costTodayUsd = costs.TodayUsd;
        CostToday = Money(costs.TodayUsd);
        Budget = budget > 0 ? "/ " + Money(budget) + " today" : "today · no daily limit";
        BudgetFraction = budget > 0 ? (double)Math.Min(1m, costs.TodayUsd / budget) : 0;
        IsOverBudget = budget > 0 && costs.TodayUsd > budget;
        CostWeek = Money(costs.Last7DaysUsd) + " in 7 days";
        var (spent, reserved) = DailyBudget.Today(_projection.Runs, CostSummary.Other(_retros, _assistant), _now(), TimeZoneInfo.Local, _isHostAlive);
        _budgetWarning = DailyBudget.Warning(budget, spent, reserved);
        IsBudgetLow = _budgetWarning is not null && !IsOverBudget;
        var estimate = costs.EstimatedTodayUsd > 0 ? $" Today's {Money(costs.EstimatedTodayUsd)} is an estimate: runs that ended without reporting their cost count their whole budget." : "";
        CostTip = (_budgetWarning is null ? CostWeek : $"{_budgetWarning} {CostWeek}.") + estimate;

        Limits.Clear();
        if (_projection.Limits.TryGetValue(AgentNames.ClaudeCode, out var limits))
        {
            foreach (var window in limits.Windows)
            {
                Limits.Add(new LimitBarViewModel(
                    "claude " + window.Name switch { "five_hour" => "5h", "seven_day" => "7d", var other => other.Replace("seven_day", "7d").Replace("five_hour", "5h").Replace('_', ' ') },
                    Math.Clamp(window.Utilization, 0, 1),
                    $"{window.Utilization:P0}",
                    window.ResetsAt is { } at ? "resets " + at.ToLocalTime().ToString(at - _now() < TimeSpan.FromDays(1) ? "HH:mm" : "ddd HH:mm", CultureInfo.InvariantCulture) : ""));
            }
        }
    }

    // ── Selection ─────────────────────────────────────────────────────────────

    partial void OnSelectedProjectChanged(ProjectViewModel? value)
    {
        if (value is not null)
        {
            ProjectPick = value;
            Stages.Clear(); // the workflow describes the newly picked project
        }
        else
        {
            Screen = ProjectScreen.Runs;
        }

        OnPropertyChanged(nameof(MapButtonText));
        OnPropertyChanged(nameof(MapButtonTip));
        _ = CheckSelectedProjectGitAsync(value);
        _selectedRowKey = null;
        _ticketCollapsed = false;
        SelectedRow = value?.Rows.FirstOrDefault(r => r.IsTicket);
    }

    partial void OnSelectedRowChanged(PlanRowViewModel? oldValue, PlanRowViewModel? newValue)
    {
        if (_rebuildingRows)
        {
            return; // the list is being rebuilt; the selection is restored afterwards
        }

        if (newValue is { IsHeader: true })
        {
            SelectedRow = oldValue is { IsTicket: true } ? oldValue : null; // headers are not selectable
            return;
        }

        SyncExpanded();
        if (newValue?.Key != _selectedRowKey)
        {
            // Another ticket: prefill run settings from its project, forget the half-made decision.
            StartAgent = KnownAgent(SelectedProject?.Config?.Agent);
            StartModel = SelectedProject?.Config?.Model ?? "";
            StartReviewAgent = KnownAgent(SelectedProject?.Config?.ReviewAgent);
            StartReviewModel = SelectedProject?.Config?.ReviewModel ?? "";
            var earlier = newValue?.Item is { } picked && SelectedProject is { } owner
                ? _projection.Runs.Where(r => r.TicketId == picked.TicketId && r.EvaluationId is null && Plan.BelongsTo(r, owner.Path)).Max(r => r.BudgetUsd)
                : null;
            _earlierBudget = earlier;
            PrefillBudget(earlier);
            StartProfile = NoProfile;
            // A later round keeps its profile; a first round gets the project's default profile.
            StartProfile = _config.FindProfile(newValue?.Item?.LatestRun is { } latest ? latest.Profile : SelectedProject?.Config?.Profile)?.Name ?? NoProfile;
            PrefillFromPlan(newValue?.Item);
            PrefillFromLatestRun(newValue?.Item);
            StartBranch = "";
            ActionError = null;
            OnPropertyChanged(nameof(StartBranchPlaceholder));
            DecisionNote = "";
            CancelConfirm();
            DetailTab = newValue?.Item?.State is TicketState.Running ? 2 : 0; // a running ticket shows its steps
            _lastPullRequestSync = DateTimeOffset.MinValue; // show the selected PR's state soon
        }

        _selectedRowKey = newValue?.Key;
        _ = LoadChangesAsync();
        NotifyReview();
        NotifyPaused();
        TicketRuns.Clear();
        SyncTicketRuns();
        OnPropertyChanged(nameof(StartBlockedReason));
        OnPropertyChanged(nameof(CanStart));
    }

    /// <summary>The selected ticket's runs, newest first; the newest is selected by default.</summary>
    private void SyncTicketRuns()
    {
        var wanted = SelectedRow?.Item is { } item && SelectedProject is { } project
            ? _items.Values
                .Where(r => r.TicketId == item.TicketId && r.Summary.EvaluationId is null && Plan.BelongsTo(r.Summary, project.Path)) // evaluation runs only test instructions
                .OrderByDescending(r => r.Summary.StartedAt)
                .ToList()
            : [];

        if (!wanted.SequenceEqual(TicketRuns))
        {
            var selected = SelectedRun;
            var previous = TicketRuns.ToList();
            TicketRuns.Clear();
            foreach (var run in wanted)
            {
                TicketRuns.Add(run);
            }

            // A new run of this ticket takes the selection; otherwise keep what the owner picked.
            var newRunAppeared = wanted.Count > 0 && !previous.Contains(wanted[0]);
            SelectedRun = selected is not null && wanted.Contains(selected) && !newRunAppeared
                ? selected
                : wanted.FirstOrDefault();
        }
        else if (SelectedRun is null && wanted.Count > 0)
        {
            SelectedRun = wanted[0];
        }
    }

    partial void OnSelectedRunChanged(RunItemViewModel? value)
    {
        OnPropertyChanged(nameof(CanStop));
        Lines.Clear();
        if (value is not null && _lines.TryGetValue(value.RunId, out var lines))
        {
            foreach (var line in lines)
            {
                Lines.Add(line);
            }
        }

        LinesAppended?.Invoke(this, EventArgs.Empty);
        NotifyRunDetail();
    }

    /// <returns>True when a line was added to the selected run.</returns>
    private bool Apply(StoredEvent stored)
    {
        _retros.Apply(stored);
        _evaluations.Apply(stored);
        _assistant.Apply(stored);
        _plans.Apply(stored);
        _held.Apply(stored);
        var summary = _projection.Apply(stored);
        AddToFeed(stored);
        if (summary is null)
        {
            return false;
        }

        if (_items.TryGetValue(summary.RunId, out var item))
        {
            item.Update(summary);
        }
        else
        {
            item = new RunItemViewModel(summary, _isHostAlive);
            _items[summary.RunId] = item;
            _lines[summary.RunId] = [];
        }

        if (EventLineViewModel.From(stored.Event) is not { } line)
        {
            return false;
        }

        _lines[summary.RunId].Add(line);
        if (SelectedRun == item)
        {
            Lines.Add(line);
            return true;
        }

        return false;
    }

    private static bool TryParseBudget(string text, out decimal budget) =>
        Usd.TryParse(text, out budget);

    private static string Money(decimal usd) => "$" + usd.ToString("0.00", CultureInfo.InvariantCulture);
}
