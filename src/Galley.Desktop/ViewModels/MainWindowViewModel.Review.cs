using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

public sealed record FileChangeViewModel(string Path, int? Added, int? Deleted)
{
    public string Stats => Added is null ? "binary" : $"+{Added} −{Deleted}";
}

public enum DiffLineKind
{
    Context,
    Added,
    Removed,
    Hunk,
    Meta,
}

public sealed record DiffLineViewModel(string Text, DiffLineKind Kind)
{
    public bool IsAdded => Kind == DiffLineKind.Added;
    public bool IsRemoved => Kind == DiffLineKind.Removed;
    public bool IsHunk => Kind == DiffLineKind.Hunk;
    public bool IsMeta => Kind == DiffLineKind.Meta;

    public static IEnumerable<DiffLineViewModel> Parse(string diff) =>
        diff.Replace("\r\n", "\n").Split('\n').Select(line => new DiffLineViewModel(line, line switch
        {
            _ when line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) => DiffLineKind.Meta,
            _ when line.StartsWith("diff --git", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal) || line.StartsWith("new file", StringComparison.Ordinal) => DiffLineKind.Meta,
            _ when line.StartsWith("@@", StringComparison.Ordinal) => DiffLineKind.Hunk,
            _ when line.StartsWith('+') => DiffLineKind.Added,
            _ when line.StartsWith('-') => DiffLineKind.Removed,
            _ => DiffLineKind.Context,
        }));
}

/// <summary>One Intent line with the reviewer's verdict, if the latest run was reviewed.</summary>
public sealed record IntentLineViewModel(string Text, IntentStatus? Status, string? Reason)
{
    public bool IsJudged => Status is not null;
    public bool IsMet => Status == IntentStatus.Met;
    public bool IsPartly => Status == IntentStatus.Partly;
    public bool IsMissed => Status == IntentStatus.Missed;
    public string StatusText => Status?.ToString().ToLowerInvariant() ?? "";

    /// <summary>The prototype's marks: ✓ met, ~ partly, ✗ missed.</summary>
    public string Mark => Status switch { IntentStatus.Met => "✓", IntentStatus.Partly => "~", IntentStatus.Missed => "✗", _ => "•" };
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);

    /// <summary>Verdicts belong to the lines they were given for; if the ticket's Intent changed since, they are not shown.</summary>
    public static IReadOnlyList<IntentLineViewModel> Of(PlanItem? item) => Of(item, item?.LatestRun);

    /// <summary>The ticket's intent with the verdicts of the review of <paramref name="run"/> (the latest run, or the one being looked at).</summary>
    public static IReadOnlyList<IntentLineViewModel> Of(PlanItem? item, RunSummary? run)
    {
        var verdicts = run?.Review is { Error: null } review ? review.Intent : [];
        return (item?.Intent ?? []).Select((line, i) =>
            verdicts.ElementAtOrDefault(i) is { } v && v.Line == line
                ? new IntentLineViewModel(line, v.Status, v.Reason)
                : new IntentLineViewModel(line, null, null)).ToList();
    }
}

/// <summary>Review of the selected ticket: its changes, its pull request and the owner's decision.</summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan PullRequestSyncInterval = TimeSpan.FromSeconds(30);

    private readonly IPullRequests _pullRequests;
    private readonly ReviewActions _review;
    private readonly Action<string> _openUrl;
    private readonly Dictionary<string, PullRequestStatus> _pullRequestStatus = [];
    private DateTimeOffset _lastPullRequestSync = DateTimeOffset.MinValue;
    private string? _changesKey;
    private string? _changesBaseRef;
    private Func<Task>? _pendingAction;
    private Func<bool>? _pendingAllowed;
    private string? _pendingTarget;

    // ── Changes ───────────────────────────────────────────────────────────────

    public ObservableCollection<FileChangeViewModel> Changes { get; } = [];
    public ObservableCollection<DiffLineViewModel> DiffLines { get; } = [];

    [ObservableProperty] public partial FileChangeViewModel? SelectedChange { get; set; }
    [ObservableProperty] public partial string ChangesSummary { get; set; } = "";

    public bool HasChanges => Changes.Count > 0;

    // ── Decision ──────────────────────────────────────────────────────────────

    [ObservableProperty] public partial string DecisionNote { get; set; } = "";

    /// <summary>The tab of the expanded row: 0 = Review, 1 = Changes, 2 = Steps (shown while the ticket runs).</summary>
    [ObservableProperty] public partial int DetailTab { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenPr), nameof(CanMerge), nameof(CanSendBack), nameof(CanDrop))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfirming), nameof(IsConfirmingCleanup), nameof(IsConfirmingPlan))]
    public partial string? ConfirmText { get; set; }

    public bool IsConfirming => ConfirmText is not null && !_confirmingCleanup && !_confirmingPlan;

    /// <summary>The question is about the plan (Cancel plan): asked in the plan's own strip, which is on screen whatever ticket is open.</summary>
    public bool IsConfirmingPlan => ConfirmText is not null && _confirmingPlan;

    private bool _confirmingPlan;

    /// <summary>The question is about cleaning the project up (shown at the plan, not at a ticket).</summary>
    public bool IsConfirmingCleanup => ConfirmText is not null && _confirmingCleanup;

    private bool _confirmingCleanup;

    private PlanItem? Ticket => SelectedRow?.Item;

    private PullRequestStatus? SelectedPullRequestStatus =>
        Ticket is { } item && SelectedProject is { } project ? _pullRequestStatus.GetValueOrDefault(Key(project.Path, item.TicketId)) : null;

    public bool HasPullRequest => Ticket?.PullRequestNumber is not null;
    public string? PullRequestUrl => Ticket?.PullRequestUrl;

    public string PullRequestText => Ticket?.PullRequestNumber is not { } number ? ""
        // Decided: what the log says, not the state read from GitHub before the decision.
        : Ticket.Decision is { Decision: TicketDecision.Merged } ? $"Pull request #{number} · merged"
        : Ticket.Decision is { Decision: TicketDecision.Dropped } ? $"Pull request #{number} · closed"
        : SelectedPullRequestStatus switch
        {
            null => $"Pull request #{number}",
            { IsMerged: true } => $"Pull request #{number} · merged",
            { IsClosed: true } => $"Pull request #{number} · closed",
            { HasConflicts: true } => $"Pull request #{number} · open · conflicts with the base branch",
            { ChecksRunning: true } => $"Pull request #{number} · open · GitHub checks running",
            { Mergeable: "MERGEABLE" } => $"Pull request #{number} · open · can be merged",
            _ => $"Pull request #{number} · open",
        };

    public bool PullRequestHasConflicts => SelectedPullRequestStatus?.HasConflicts == true;

    /// <summary>GitHub is still running the pull request's checks; a repository that requires them refuses a merge until they pass.</summary>
    public bool PullRequestChecksRunning => SelectedPullRequestStatus is { IsOpen: true, ChecksRunning: true };

    /// <summary>The ticket can still be decided about (it is not running, merged or dropped).</summary>
    private bool IsOpenForDecision => Ticket is { State: TicketState.NeedsYou or TicketState.InReview or TicketState.Failed or TicketState.Stopped or TicketState.Abandoned };

    public bool HasDecisions => IsOpenForDecision;

    public bool CanOpenPr => !IsBusy && Ticket is { State: TicketState.NeedsYou, PullRequestNumber: null, LatestRun.Branch: not null };

    // ── Review again ──────────────────────────────────────────────────────────

    /// <summary>Reviews being done again: the run, when it was asked for, and the review the run had then.</summary>
    private readonly Dictionary<string, (DateTimeOffset At, long? Had)> _reviewingAgain = [];

    private bool IsReviewingAgain => Ticket?.LatestRun is { } run && _reviewingAgain.TryGetValue(run.RunId, out var asked)
        && run.Review?.OccurredAt.Ticks == asked.Had && _now() - asked.At < TimeSpan.FromMinutes(20);

    /// <summary>The latest run is finished and has no review to go by: none, or one that failed.</summary>
    public bool CanReviewAgain => !IsBusy && !IsReviewingAgain
        && Ticket is { State: TicketState.NeedsYou or TicketState.InReview, LatestRun: { Status: not RunStatus.Running, WorktreePath: not null, Review: null or { Error: not null } } };

    public string? ReviewAgainText => IsReviewingAgain ? "Reviewing again… the result shows up here when it is done." : null;

    /// <summary>Reviews the latest run again with the budget in the field: a review costs money, and this click is the go for it.</summary>
    [RelayCommand]
    private async Task ReviewAgain()
    {
        if (!CanReviewAgain || Ticket?.LatestRun is not { } run || SelectedProject is not { } project)
        {
            return;
        }

        if (RunBudget(out var budget) is { } badBudget)
        {
            StatusText = badBudget;
            return;
        }

        try
        {
            var chosen = Trimmed(StartReviewModel) is { } model && model != IntentReview.Off ? model : null;
            var request = new ReviewLaunchRequest { RunId = run.RunId, ProjectPath = project.Path, Agent = StartReviewAgent, Model = chosen, BudgetUsd = budget };
            var planned = DailyBudget.Planned(budget, StartReviewAgent, null);
            if (RunBudgetIsOpen && Galley.Core.Agents.AgentNames.ReportsCost(StartReviewAgent) && NothingLeftToday() is not null)
            {
                // Nothing is left of the day: 0 would mean "no limit" to the review, so it waits with an amount of its own.
                request = request with { BudgetUsd = 1.00m };
                planned = DailyBudget.Planned(1.00m, StartReviewAgent, null);
            }

            if (BudgetRefusal(planned) is { } hold)
            {
                await HoldAsync(project, "review", Ticket.TicketId, $"Review of {Ticket.TicketId}", request.Arguments, planned, openBudget: false, hold);
                return;
            }

            _launcher.StartReview(request, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
            _reviewingAgain[run.RunId] = (_now(), run.Review?.OccurredAt.Ticks);
            StatusText = $"Reviewing {Ticket.TicketId} again…";
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            StatusText = e.Message;
        }

        NotifyReview();
    }

    public bool CanMerge => !IsBusy && Ticket is { State: TicketState.InReview } && !PullRequestHasConflicts && !PullRequestChecksRunning;

    public string? MergeBlockedReason => Ticket is not { State: TicketState.InReview } ? null
        : PullRequestHasConflicts ? "The pull request conflicts with the base branch. Send it back: the agent merges the latest base branch and resolves the conflicts."
        : PullRequestChecksRunning ? "GitHub is still running the pull request's checks. Merge unlocks when they finish (usually a minute or two)."
        : CheckFailed ? "The check failed. Send it back, or merge anyway: you will be asked to confirm."
        : null;

    public string MergeLabel => CheckFailed || MergeConcern is not null ? "Merge anyway" : "Merge";

    /// <summary>
    /// Why Galley would not merge this on its own (the same list the Assistant's merge goes by, <see cref="MergeGate"/>):
    /// no review or a failed one, intent not met, open findings, nothing that checked the work, a refusal on GitHub.
    /// The owner may merge anyway; he is asked first and told this. What only needs waiting for is not a concern.
    /// </summary>
    private string? MergeConcern =>
        Ticket is { State: TicketState.InReview } item && SelectedProject is { } project
        && _pullRequestStatus.GetValueOrDefault(Key(project.Path, item.TicketId)) is { } status
        && MergeGate.Refusal(item, status, []) is { Later: false } refusal
            ? refusal.Reason
            : null;

    // ── Check and reviewer ────────────────────────────────────────────────────

    private CheckFinished? LatestCheck => Ticket?.LatestRun is { Status: not RunStatus.Running } run ? run.Check : null;
    private ReviewFinished? LatestReview => Ticket?.LatestRun is { Status: not RunStatus.Running } run ? run.Review : null;

    public bool HasCheck => LatestCheck is not null;
    public bool CheckPassed => LatestCheck?.Passed == true;
    public bool CheckFailed => LatestCheck is { Passed: false };

    public string CheckText => LatestCheck switch
    {
        null => "",
        { Passed: true } c => $"Check passed · {c.Command} · {Seconds(c.DurationMs)}",
        { TimedOut: true } c => $"Check timed out · {c.Command} · {Seconds(c.DurationMs)}",
        { ExitCode: { } code } c => $"Check failed · {c.Command} · exit {code}",
        var c => $"Check failed · {c.Command}",
    };

    public string CheckOutput => LatestCheck?.Output ?? "";
    public bool HasCheckOutput => CheckFailed && CheckOutput.Length > 0;

    public bool HasReview => LatestReview is not null;

    public string ReviewText => LatestReview switch
    {
        null => "",
        { Error: "error_max_budget_usd" } r => $"No review ({r.Model ?? r.Agent}): the reviewer ran out of budget"
            + (r.CostUsd is { } spent ? $" after {Money(spent)}" : "")
            + ". A run's budget covers its author and its reviewer; the reviewer gets what the author left. Review again with a budget of its own, below.",
        { Error: { } error } r => $"No review ({r.Model ?? r.Agent}): {error}",
        var r => $"Review by {r.Model ?? r.Agent}{(r.CostUsd is { } cost ? $" · {Money(cost)}" : "")}"
            + (r.Intent.Count > 0 ? $" · {r.Intent.Count(v => v.Status == IntentStatus.Met)}/{r.Intent.Count} intent lines met" : "")
            + (string.IsNullOrWhiteSpace(r.Summary) ? "" : $"\n{r.Summary}"),
    };

    public IReadOnlyList<FindingViewModel> ReviewFindings => Ticket?.LatestRun is { Status: not RunStatus.Running, Review: { } review } run
        ? [.. review.Findings.Select(f => new FindingViewModel(f, run.DismissedFindings.Contains(f)))]
        : [];

    public bool HasReviewFindings => ReviewFindings.Count > 0;

    /// <summary>"Not a problem" on a finding, or taking that back: recorded, so the agent and later reviews leave it alone.</summary>
    [RelayCommand]
    private async Task DecideFinding(FindingViewModel? finding)
    {
        if (finding is null || Ticket?.LatestRun is not { Status: not RunStatus.Running } run)
        {
            return;
        }

        await _eventLog.AppendAsync(new FindingDecided { RunId = run.RunId, Finding = finding.Text, Dismissed = !finding.IsDismissed });
        await RefreshAsync();
    }

    /// <summary>The reviewer's remarks that do not block a merge.</summary>
    public IReadOnlyList<string> ReviewNotes => LatestReview?.Notes ?? [];

    /// <summary>Said above the notes of a review that found nothing else, so the owner does not send the work back for them out of habit.</summary>
    public bool ReviewHasOnlyNotes => LatestReview is { Error: null } review && review.Findings.Count + review.Notes.Count > 0
        && ReviewFindings.All(f => f.IsDismissed) && review.Intent.All(v => v.Status == IntentStatus.Met);

    private static string Seconds(long ms) => (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    public bool CanSendBack => !IsBusy && IsOpenForDecision && SendBackBlockedReason is null;

    /// <summary>The ticket has had as many rounds as the owner's limit allows: another one is asked about first.</summary>
    public bool AtRoundLimit => _config.RoundLimit > 0 && Ticket?.LatestRun?.Round >= _config.RoundLimit;

    public string? RoundLimitNote => AtRoundLimit && IsOpenForDecision
        ? $"Round {Ticket!.LatestRun!.Round} of {_config.RoundLimit}: the round limit is reached. Merge it, drop it, or send it back knowingly (you will be asked)."
        : null;

    /// <summary>Same rules as starting a run, plus a worktree to continue in.</summary>
    public string? SendBackBlockedReason => Ticket switch
    {
        null => null,
        { SourcePath: null } => "The ticket file is gone; a new round needs it.",
        { LatestRun.WorktreePath: null } => "The last run has no worktree to continue in.",
        _ when SelectedProject is not { IsRegistered: true } => "Add this repository as a project first.",
        { } starting when IsStarting(SelectedProject.Path, starting) => "A run of this ticket is being started.",
        _ when RunBudget(out _) is { } badBudget => badBudget,
        _ => null, // today's budget does not block: a round it does not cover waits
    };

    public bool CanDrop => !IsBusy && IsOpenForDecision;

    // ── Commands ──────────────────────────────────────────────────────────────

    [RelayCommand]
    private Task OpenPr() => RequestAsync(() => CanOpenPr, _config.Confirm.OpenPr,
        () => $"Push {Ticket?.LatestRun?.Branch} to GitHub and open a pull request?",
        async () =>
        {
            var pr = await _review.OpenPullRequestAsync(Ticket!);
            StatusText = $"Opened pull request #{pr.Number}.";
        });

    /// <summary>A failed check never stops the owner, but merging over it always takes a confirmation.</summary>
    /// <summary>For tests: where a run's branch stands locally (default: git), for merging runs that recorded no head.</summary>
    public Func<RunSummary, Task<string?>>? ReadBranchHead { get; set; }

    private static async Task<string?> DefaultBranchHeadAsync(RunSummary run)
    {
        if (run is not { RepositoryRoot: { } root, Branch: { } branch } || !Directory.Exists(root))
        {
            return null;
        }

        var (exitCode, head, _) = await GitCli.TryRunAsync(root, "rev-parse", "--verify", "--quiet", $"refs/heads/{branch}^{{commit}}");
        return exitCode == 0 && head.Trim().Length > 0 ? head.Trim() : null;
    }

    /// <summary>
    /// The protected files this merge would change, read now and for this very run. The list on screen may be
    /// empty because it is still loading or could not be read, and "not read" must never pass for "none".
    /// </summary>
    /// <returns>Null when the changed files cannot be read.</returns>
    private async Task<IReadOnlyList<string>?> ReadProtectedChangesAsync()
    {
        if (Ticket?.LatestRun is not { RepositoryRoot: not null, Branch: not null, BaseCommit: not null } run)
        {
            return null;
        }

        try
        {
            var (_, files) = await ReadChanges(run);
            return ProtectedPaths.Changed(files.Select(f => f.Path), SelectedProject?.Config?.Protected);
        }
        catch (Exception e) when (e is GitException or IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [RelayCommand]
    private async Task Merge()
    {
        if (!CanMerge)
        {
            return;
        }

        var touched = await ReadProtectedChangesAsync();
        var unread = touched is null;
        var named = touched is { Count: > 0 } ? string.Join(", ", touched) : null;
        await RequestAsync(() => CanMerge, _config.Confirm.Merge || CheckFailed || unread || named is not null || MergeConcern is not null,
        () => (CheckFailed ? $"The check {LatestCheck!.Command} FAILED. " : MergeConcern is { } concern ? $"Galley would not merge this on its own: {concern} " : "")
            + (IsEvaluable && _evaluations.Latest(SelectedProject!.Path, Ticket!.TicketId) is not { Finished: not null }
                ? "This instructions change was not tried on earlier tickets (Evaluate). " : "")
            + (unread ? "The changed files could not be read, so Galley cannot tell whether protected files are among them: look at the pull request first. " : "")
            + (named is not null ? $"This changes protected files ({named}): make sure the ticket asked for that. " : "")
            + $"Merge pull request #{Ticket?.PullRequestNumber} into {Ticket?.LatestRun?.BaseBranch ?? "the base branch"} ({MergeMethod})? {ChangesSummary}. {AfterMergeWarning}This cannot be undone.",
        async () =>
        {
            var note = CheckFailed ? Join($"Merged although the check {LatestCheck!.Command} failed.", NoteOrNull()) : NoteOrNull();
            await _review.MergeAsync(Ticket!, MergeMethod, note: note);
            StatusText = $"Merged {Ticket?.TicketId}.";
        });
    }

    private static string Join(string first, string? second) => second is null ? first : $"{first} {second}";

    [RelayCommand]
    private Task SendBack() => RequestAsync(() => CanSendBack, _config.Confirm.SendBack || AtRoundLimit,
        () => (AtRoundLimit ? $"{Ticket?.TicketId} has had {Ticket?.LatestRun?.Round} rounds and the round limit is {_config.RoundLimit}. " : "")
            + $"Send {Ticket?.TicketId} back for round {(Ticket?.LatestRun?.Round ?? 1) + 1}{(PullRequestHasConflicts ? " (merging the latest base branch first)" : "")}?",
        () => StartNextRoundAsync(NoteOrNull(), PullRequestHasConflicts));

    /// <summary>Records the send back and starts the next round on the same branch.</summary>
    private async Task StartNextRoundAsync(string? note, bool mergeBase)
    {
        var item = Ticket!;
        var run = item.LatestRun!;
        TryRunBudget(out var budget);
        if (item.State == TicketState.Running)
        {
            throw new InvalidOperationException($"{item.TicketId} is running; two agents cannot share a worktree.");
        }

        var request =
            new LaunchRequest
            {
                TicketPath = item.SourcePath!,
                ProjectPath = SelectedProject!.Path,
                Profile = ProfileForLaunch ?? (run.Profile is null ? null : Galley.Core.Projects.AgentProfile.None),
                Agent = StartAgent,
                Model = string.IsNullOrWhiteSpace(StartModel) ? null : StartModel.Trim(),
                ReviewAgent = StartReviewAgent,
                ReviewModel = ReviewModelForLaunch,
                BudgetUsd = budget > 0 ? RunBudgetToLaunch : budget,
                Allow = SelectedProject.Config?.Allow ?? [],
                ContinueRunId = run.RunId,
                Note = note,
                MergeBase = mergeBase,
            };
        if (RunHoldReason is { } hold)
        {
            // Nothing is recorded as sent back yet: that happens when the round really starts.
            await HoldAsync(SelectedProject, "round", item.TicketId, $"{item.TicketId} round {run.Round + 1}", ProcessRunLauncher.BuildArguments(request),
                PlannedRunUsd, RunBudgetIsOpen, hold, sendBack: true, note: note);
            return;
        }

        var decidedAt = DateTimeOffset.UtcNow; // before the round starts, so the decision belongs to the run it judged
        Launch(() => _launcher.Start(request, StartFailed(SelectedProject.Path, item.TicketId)));
        MarkStarting(SelectedProject.Path, item);
        await _review.RecordSendBackAsync(item, note, at: decidedAt);
        StatusText = $"Sent {item.TicketId} back; round {run.Round + 1} is starting…";
    }

    [RelayCommand]
    private Task Drop() => RequestAsync(() => CanDrop, _config.Confirm.Drop,
        () => $"Drop {Ticket?.TicketId}?{(HasPullRequest ? $" Pull request #{Ticket?.PullRequestNumber} will be closed." : "")} The branch is kept.",
        async () =>
        {
            await _review.DropAsync(Ticket!, NoteOrNull());
            StatusText = $"Dropped {Ticket?.TicketId}.";
        });

    [RelayCommand]
    private async Task Confirm()
    {
        if (IsBusy)
        {
            return; // another action is under way; the question stays and can be answered after it
        }

        var (action, allowed, target) = (_pendingAction, _pendingAllowed, _pendingTarget);
        CancelConfirm();
        if (action is null)
        {
            return;
        }

        // "Yes" answers the question that was asked: about that ticket, in the state it was in.
        if (target is not null && target != DecisionTarget() || allowed?.Invoke() == false)
        {
            ActionError = "Nothing was done: what the question was about has changed meanwhile. Click the button again.";
            StatusText = "Nothing was done: what the question was about has changed. Ask again.";
            return;
        }

        await RunActionAsync(action);
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        _pendingAction = null;
        _pendingAllowed = null;
        _pendingTarget = null;
        ConfirmText = null;
        _confirmingCleanup = false;
        _confirmingPlan = false;
    }

    /// <summary>What a decision is about: the selected ticket, its latest run and its state. A question lives only as long as this stays the same.</summary>
    private string DecisionTarget() => $"{SelectedProject?.Path}|{Ticket?.TicketId}|{Ticket?.LatestRun?.RunId}|{Ticket?.State}";

    /// <summary>Withdraws an open question when the ticket it was asked about moved on (a refresh, another selection).</summary>
    private void DropStaleQuestion()
    {
        if (_pendingAction is not null && _pendingTarget is not null && _pendingTarget != DecisionTarget())
        {
            CancelConfirm();
        }
    }

    [RelayCommand]
    private void OpenPullRequestInBrowser()
    {
        if (PullRequestUrl is { } url)
        {
            _openUrl(url);
        }
    }

    private string MergeMethod => SelectedProject?.Config?.MergeMethod ?? "merge";

    private string? NoteOrNull() => string.IsNullOrWhiteSpace(DecisionNote) ? null : DecisionNote.Trim();

    private Task RequestAsync(bool confirm, Func<string> question, Func<Task> action, bool needsTicket = true) =>
        RequestAsync(null, confirm, question, action, needsTicket);

    /// <param name="allowed">The action's own condition: checked now and again when the question is answered, not only by a button's enabled state.</param>
    private async Task RequestAsync(Func<bool>? allowed, bool confirm, Func<string> question, Func<Task> action, bool needsTicket = true)
    {
        if (IsBusy || needsTicket && Ticket is null || allowed?.Invoke() == false)
        {
            return;
        }

        if (confirm)
        {
            _pendingAction = action;
            _pendingAllowed = allowed;
            _pendingTarget = needsTicket ? DecisionTarget() : null;
            _confirmingCleanup = false;
            _confirmingPlan = false;
            ConfirmText = question();
            return;
        }

        await RunActionAsync(action);
    }

    /// <summary>
    /// Starts a background process (a run, a retro, an evaluation). Whatever stops it from starting — galley.exe
    /// missing, no rights — becomes an ordinary "could not start" for the owner, not a crash of the command.
    /// </summary>
    private static void Launch(Action start)
    {
        try
        {
            start();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
        {
            throw new InvalidOperationException("Could not start it: " + e.Message, e);
        }
    }

    /// <summary>
    /// What went wrong with the last thing the owner clicked (a merge, a pull request, an approval), shown next
    /// to the buttons until he closes it or does something else. The status bar alone is too easy to miss.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActionError))]
    public partial string? ActionError { get; set; }

    public bool HasActionError => ActionError is not null;

    [RelayCommand]
    private void DismissActionError() => ActionError = null;

    /// <summary>An error nothing caught (see the app's last-resort handler): said where failed actions are said, and the busy state is let go.</summary>
    public void ReportUnexpected(string message)
    {
        IsBusy = false;
        ActionError = message;
        StatusText = message;
    }

    private async Task RunActionAsync(Func<Task> action)
    {
        if (IsBusy)
        {
            return; // one action at a time: the first to end would otherwise free the buttons for the other
        }

        IsBusy = true;
        ActionError = null;
        try
        {
            var before = StatusText;
            await action();
            var said = StatusText != before ? StatusText : null;
            DecisionNote = "";
            _lastPullRequestSync = DateTimeOffset.MinValue; // re-read pull requests now
            await RefreshAfterActionAsync();
            StatusText = said ?? StatusText; // what the action said about itself outlives its own refresh
        }
        catch (Exception e) when (e is GitException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            ActionError = e.Message;
            StatusText = e.Message; // also a background process that could not be started (galley.exe missing, no rights)
            try
            {
                // Recorded, so the Assistant can see what the owner saw when he asks it why something did not work.
                await _eventLog.AppendAsync(new ActionFailed
                {
                    RunId = $"action-{_now().UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("n")[..4]}",
                    ProjectPath = SelectedProject?.Path, TicketId = Ticket?.TicketId, Error = e.Message,
                });
            }
            catch (Exception log) when (log is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                // the message is on screen; not being able to record it must not hide it
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    // ── Refresh ───────────────────────────────────────────────────────────────

    /// <summary>Reads open pull requests from GitHub now and then; records merges and closes done on GitHub.</summary>
    private async Task SyncPullRequestsAsync()
    {
        if (_now() - _lastPullRequestSync < PullRequestSyncInterval)
        {
            return;
        }

        _lastPullRequestSync = _now();
        foreach (var project in Projects)
        {
            foreach (var item in project.Items.Where(i => i.State == TicketState.InReview))
            {
                try
                {
                    if (await _review.SyncAsync(item) is { } status)
                    {
                        _pullRequestStatus[Key(project.Path, item.TicketId)] = status;
                    }
                }
                catch (GitException)
                {
                    // offline or gh not logged in: keep the last known status
                }
            }
        }
    }

    /// <summary>Loads the selected ticket's changes when its latest finished run changed.</summary>
    private async Task LoadChangesAsync()
    {
        var run = Ticket?.LatestRun;
        var key = run is { Status: not RunStatus.Running, Branch: not null, RepositoryRoot: not null, BaseCommit: not null }
            ? $"{run.RunId}|{run.Commit}|{run.PushedAt}|{run.Status}"
            : null;
        if (key == _changesKey)
        {
            return;
        }

        _changesKey = key;
        Changes.Clear();
        ChangeRows.Clear();
        DiffLines.Clear();
        ChangesSummary = "";
        if (key is null)
        {
            NotifyChanges();
            return;
        }

        try
        {
            var (baseRef, files) = await ReadChanges(run!);
            if (_changesKey != key)
            {
                return; // another ticket was selected meanwhile: these are not its changes
            }

            _changesBaseRef = baseRef;
            foreach (var change in files)
            {
                Changes.Add(new FileChangeViewModel(change.Path, change.Added, change.Deleted));
            }

            ChangesSummary = $"{Changes.Count} file{(Changes.Count == 1 ? "" : "s")}, +{Changes.Sum(c => c.Added ?? 0)} −{Changes.Sum(c => c.Deleted ?? 0)}";
            SelectedChange = Changes.FirstOrDefault();
            RebuildChangeRows();
        }
        catch (GitException e) when (_changesKey == key)
        {
            ChangesSummary = "Cannot read the changes: " + e.Message;
        }
        catch (GitException)
        {
            return;
        }

        NotifyChanges();
    }

    private void NotifyChanges()
    {
        foreach (var name in (string[])[nameof(HasChanges), nameof(ProtectedChanges), nameof(HasProtectedChanges), nameof(ProtectedText), nameof(SelectedChecks)])
        {
            OnPropertyChanged(name);
        }
    }

    private Func<RunSummary, Task<(string BaseRef, IReadOnlyList<FileChange> Files)>>? _readChanges;

    /// <summary>For tests: how a run's changed files are read (default: git).</summary>
    public Func<RunSummary, Task<(string BaseRef, IReadOnlyList<FileChange> Files)>> ReadChanges
    {
        get => _readChanges ??= async run =>
        {
            var baseRef = await GitChanges.BaseRefAsync(run.RepositoryRoot!, run.BaseBranch, run.BaseCommit!);
            return (baseRef, await GitChanges.FilesAsync(run.RepositoryRoot!, baseRef, run.Branch!));
        };
        set => _readChanges = value;
    }

    /// <summary>Changed files that decide how work is checked or how agents behave (.galley/ and the project's "protected").</summary>
    public IReadOnlyList<string> ProtectedChanges => ProtectedPaths.Changed(Changes.Select(c => c.Path), SelectedProject?.Config?.Protected);

    public bool HasProtectedChanges => ProtectedChanges.Count > 0;

    public string ProtectedText => string.Join(", ", ProtectedChanges);

    partial void OnSelectedChangeChanged(FileChangeViewModel? value) => _ = LoadDiffAsync(value);

    private async Task LoadDiffAsync(FileChangeViewModel? change)
    {
        DiffLines.Clear();
        if (change is null || Ticket?.LatestRun is not { RepositoryRoot: { } root, Branch: { } branch } || _changesBaseRef is null)
        {
            return;
        }

        try
        {
            var diff = await GitChanges.FileDiffAsync(root, _changesBaseRef, branch, change.Path);
            if (SelectedChange != change)
            {
                return; // another file was picked meanwhile
            }

            foreach (var line in DiffLineViewModel.Parse(diff))
            {
                DiffLines.Add(line);
            }
        }
        catch (GitException e)
        {
            DiffLines.Add(new DiffLineViewModel(e.Message, DiffLineKind.Meta));
        }
    }

    private void NotifyReview()
    {
        foreach (var name in (string[])[nameof(HasPullRequest), nameof(PullRequestUrl), nameof(PullRequestText), nameof(PullRequestHasConflicts), nameof(PullRequestChecksRunning),
                     nameof(HasDecisions), nameof(CanOpenPr), nameof(CanMerge), nameof(MergeBlockedReason), nameof(CanSendBack),
                     nameof(SendBackBlockedReason), nameof(CanDrop), nameof(MergeLabel), nameof(TicketIntent), nameof(HasIntent),
                     nameof(HasCheck), nameof(CheckPassed), nameof(CheckFailed), nameof(CheckText), nameof(CheckOutput), nameof(HasCheckOutput),
                     nameof(HasReview), nameof(ReviewText), nameof(ReviewFindings), nameof(HasReviewFindings), nameof(ReviewNotes), nameof(ReviewHasOnlyNotes), nameof(AtRoundLimit), nameof(RoundLimitNote), nameof(CanReviewAgain), nameof(ReviewAgainText)])
        {
            OnPropertyChanged(name);
        }
    }

    private static string Key(string projectPath, string ticketId) => projectPath + "|" + ticketId;
}

/// <summary>One finding of the latest review, and whether the owner dismissed it.</summary>
public sealed record FindingViewModel(string Text, bool IsDismissed)
{
    public bool IsOpen => !IsDismissed;
    public string ToggleText => IsDismissed ? "Undo" : "Not a problem";
    public string ToggleTip => IsDismissed
        ? "Count it as a finding again"
        : "Dismiss this finding: the agent is not asked to fix it, and later reviews are told not to raise it again";
}
