using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Runs;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// The Assistant as the manager of the agents, as far as the owner delegated it (projects.json, "delegate"):
/// requests of a delegated kind are carried out without his approval, and Galley wakes the Assistant by itself
/// when a ticket needs a decision. Both happen only while the app is open; nothing here drops or touches a
/// limit, and a merge goes through only when <see cref="Galley.Core.Review.MergeGate"/> lets it.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>A request older than this is not carried out on its own: switching delegation on must not set off what waited for days.</summary>
    private static readonly TimeSpan DelegatedRequestAge = TimeSpan.FromMinutes(10);

    /// <summary>A wake that got no answer within this time does not hold the next one back any more.</summary>
    private static readonly TimeSpan WakeAnswerTimeout = TimeSpan.FromMinutes(15);

    /// <summary>The Assistant is woken only for runs that ended lately, not for what has been lying around.</summary>
    private static readonly TimeSpan WakeRunAge = TimeSpan.FromDays(1);

    /// <summary>What a wake is counted as against today's budget when the owner set no limit per answer.</summary>
    private const decimal WakePlannedUsd = 0.50m;

    private readonly HashSet<string> _delegatedTried = [];
    private readonly HashSet<string> _wokenNow = [];

    /// <summary>After a wake whose Assistant could not be started, the next try waits this long.</summary>
    private static readonly TimeSpan WakeRetryAfter = TimeSpan.FromMinutes(5);

    private DateTimeOffset _wakeRetryAt = DateTimeOffset.MinValue;

    /// <summary>Why the Assistant was not woken although something is due (today's budget), or what it was last woken for.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AssistantModeText))]
    public partial string ManagerNote { get; set; } = "";

    /// <summary>One line under the Assistant's name: how much it does on its own.</summary>
    public string AssistantModeText
    {
        get
        {
            var d = _config.Delegate;
            var alone = new[] { d.StartRun ? "start" : null, d.SendBack ? "send back" : null, d.OpenPr ? "pull request" : null, d.Merge ? "merge" : null, d.DraftTicket ? "tickets" : null, d.StopRun ? "stop" : null }
                .Where(s => s is not null).ToList();
            var text = alone.Count == 0 ? "asks before every action" : "acts alone: " + string.Join(", ", alone);
            return (d.Wake ? "manager on · " : "") + text + (ManagerNote.Length > 0 ? " · " + ManagerNote : "");
        }
    }

    public bool IsManagerLog => ConversationId is { } id && Delegation.IsManager(id);
    public bool HasManagerLog => _assistant.LatestManager is not null;
    public string ManagerLogText => IsManagerLog ? "Back to my chat" : "Manager log";

    /// <summary>Switches between the owner's own conversation and the one Galley woke the Assistant in.</summary>
    [RelayCommand]
    private void ToggleManagerLog()
    {
        ConversationId = IsManagerLog ? _assistant.Latest?.Id : _assistant.LatestManager?.Id ?? ConversationId;
        RefreshAssistant();
    }

    partial void OnConversationIdChanged(string? value)
    {
        OnPropertyChanged(nameof(IsManagerLog));
        OnPropertyChanged(nameof(ManagerLogText));
    }

    /// <summary>Carries out the Assistant's fresh requests of a kind the owner delegated. One that cannot be done stays for him.</summary>
    private async Task CarryOutDelegatedAsync()
    {
        if (IsBusy)
        {
            return; // the owner is in the middle of an action of his own; the next refresh is soon enough
        }

        var pending = _assistant.Conversations.SelectMany(c => c.Requests).Where(r => r.IsPending).Select(r => r.Request).ToList();
        foreach (var request in pending)
        {
            if (!Delegation.Allows(_config.Delegate, request.Action) || _now() - request.OccurredAt > DelegatedRequestAge || !_delegatedTried.Add(request.RequestId))
            {
                continue;
            }

            var round = request.Action == AssistantAction.SendBack
                ? Projects.FirstOrDefault(p => request.Project is not null && ProjectPaths.Same(p.Path, request.Project))?.Items.FirstOrDefault(i => i.TicketId == request.TicketId)?.LatestRun?.Round
                : null;
            var starts = request.Action == AssistantAction.StartRun
                ? Delegation.DelegatedStarts(_assistant.Conversations.SelectMany(c => c.Requests), request.Project, request.TicketId, _now())
                : 0;
            if (!Delegation.ActsAlone(_config, request.Action, round, starts))
            {
                continue; // at the round limit, or started for the Assistant often enough: the owner's decision again
            }

            IsBusy = true; // a merge or a pull request takes seconds at GitHub: the owner's buttons for the same thing wait
            try
            {
                var outcome = await CarryOutAsync(request, delegated: true);
                await _eventLog.AppendAsync(new AssistantRequestDecided { RunId = request.RunId, RequestId = request.RequestId, Approved = true, DecidedBy = "delegated", Outcome = outcome });
            }
            catch (Exception e) when (e is GitException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                // It stays a waiting request, and the failure is on record for the owner and for the Assistant.
                await _eventLog.AppendAsync(new ActionFailed
                {
                    RunId = $"action-{_now().UtcDateTime:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("n")[..4]}",
                    ProjectPath = request.Project, TicketId = request.TicketId,
                    Error = $"The Assistant's request \"{request.Summary}\" could not be carried out on its own: {e.Message}",
                });
            }
            finally
            {
                IsBusy = false;
            }
        }
    }

    /// <summary>
    /// The wake for a goal's next plan, when it is due: the project has an active goal, no plan in progress and none
    /// waiting, and the manager was not woken yet since the last plan (or since the goal was set).
    /// </summary>
    private (string Key, string Message)? GoalWake(ProjectViewModel project)
    {
        if (_plans.Goal(project.Path) is not { Claim: null, IsDisputed: false } goal // claimed: the acceptance check has it; disputed: the owner
            || _plans.Pending(project.Path) is not null || ProgressOf(project) is { IsActive: true }
            || project.Items.Any(i => i.State is TicketState.Running))
        {
            return null;
        }

        var key = Galley.Core.Planning.Goals.WakeKey(goal, _plans.Approved(project.Path));
        return _assistant.WokenFor.Contains(key) || _wokenNow.Contains(key)
            ? null
            : (key, Galley.Core.Planning.Goals.WakeMessage(project.Name, goal, GoalSpent(project, goal), ProgressOf(project), _config));
    }

    /// <summary>Wakes the Assistant for tickets whose run just finished or failed: one project and one wake at a time.</summary>
    private async Task WakeManagerAsync()
    {
        if (!_config.Delegate.Wake)
        {
            ManagerNote = "";
            return;
        }

        var now = _now();
        if (now < _wakeRetryAt)
        {
            return; // the Assistant could not be started a moment ago
        }

        if (_assistant.Conversations.Any(c => Delegation.IsManager(c.Id) && c.IsWaiting && c.Messages[^1].WakeFailedFor.Count == 0
                && now - c.Messages[^1].OccurredAt < WakeAnswerTimeout))
        {
            return; // it is still on the last wake
        }

        foreach (var project in Projects.Where(p => p.IsRegistered))
        {
            var due = Delegation.Due(project.Items, _assistant.WokenFor)
                .Where(i => !_wokenNow.Contains(i.LatestRun!.RunId) && now - (i.LatestRun.FinishedAt ?? i.LatestRun.StartedAt) < WakeRunAge).ToList();
            // With merging delegated, also once for a pull request whose checks on GitHub finished: to merge it, or to send it back.
            var ready = !_config.Delegate.Merge ? [] : project.Items
                .Where(i => i is { State: TicketState.InReview, LatestRun: { } run }
                    && !_assistant.WokenFor.Contains(Delegation.PullRequestWakeKey(run.RunId)) && !_wokenNow.Contains(Delegation.PullRequestWakeKey(run.RunId))
                    && now - (run.FinishedAt ?? run.StartedAt) < WakeRunAge)
                .Select(i => (Item: i, Status: _pullRequestStatus.GetValueOrDefault(Key(project.Path, i.TicketId))))
                .Where(p => p.Status is { IsOpen: true, ChecksRunning: false } s && (s.HasConflicts || s.Mergeable == "MERGEABLE"))
                .Select(p => (p.Item, Status: p.Status!))
                .OrderBy(p => p.Item.TicketId, StringComparer.Ordinal).ToList();
            // Nothing to decide and the project's goal has no plan in progress: woken once to plan the next step.
            var goalWake = due.Count == 0 && ready.Count == 0 ? GoalWake(project) : null;
            if (due.Count == 0 && ready.Count == 0 && goalWake is null)
            {
                continue;
            }

            var tickets = goalWake is null ? string.Join(", ", due.Concat(ready.Select(p => p.Item)).Select(i => i.TicketId)) : "the goal's next plan";
            if (BudgetRefusal(_config.AssistantBudgetUsd > 0 ? _config.AssistantBudgetUsd : WakePlannedUsd) is not null)
            {
                ManagerNote = $"not woken for {tickets}: today's budget is used up";
                return;
            }

            var conversation = Delegation.ManagerConversationId(project.Name, now);
            var message = goalWake?.Message ?? Delegation.WakeMessage(project.Name, due, _config, ready);
            var runs = goalWake is { } wake ? [wake.Key] : due.Select(i => i.LatestRun!.RunId).Concat(ready.Select(p => Delegation.PullRequestWakeKey(p.Item.LatestRun!.RunId))).ToList();
            _wokenNow.UnionWith(runs);
            await _eventLog.AppendAsync(new AssistantMessage { RunId = conversation, OccurredAt = now, Role = Delegation.GalleyRole, Text = message, WokenFor = runs });
            try
            {
                _launcher.StartAsk(
                    new AskLaunchRequest
                    {
                        ConversationId = conversation,
                        Message = message,
                        Recorded = true,
                        Model = string.IsNullOrWhiteSpace(AssistantModel) ? null : AssistantModel.Trim(),
                        Agent = AssistantAgent == AgentNames.ClaudeCode ? null : AssistantAgent,
                        BudgetUsd = _config.AssistantBudgetUsd > 0 ? _config.AssistantBudgetUsd : null,
                    },
                    reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
            {
                // The wake is in the log (the Assistant reads it from there) and the Assistant never started: said in
                // the log too, which makes these runs due again, and tried again a little later rather than at once.
                await _eventLog.AppendAsync(new AssistantMessage
                {
                    RunId = conversation, OccurredAt = now, Role = Delegation.GalleyRole,
                    Text = $"(The Assistant could not be started for this: {e.Message})", WakeFailedFor = runs,
                });
                _wokenNow.ExceptWith(runs);
                _wakeRetryAt = now + WakeRetryAfter;
                ManagerNote = $"could not wake for {tickets}: {e.Message}";
                return;
            }

            ManagerNote = $"woken {now.ToLocalTime():HH:mm} for {tickets}";
            return;
        }
    }

    private async Task SaveDelegate(Func<DelegateSettings, DelegateSettings> change)
    {
        var config = await GalleyConfig.LoadAsync(_configPath);
        config = config with { Delegate = change(config.Delegate) };
        await config.SaveAsync(_configPath);
        _config = config;
        StatusText = "Rules saved to projects.json.";
        OnPropertyChanged(nameof(AssistantModeText));
        RefreshWorkflow();
    }
}
