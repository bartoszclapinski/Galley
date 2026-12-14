using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Agents;
using Galley.Core.Assistant;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Projects;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;
using Galley.Desktop.Services;

namespace Galley.Desktop.ViewModels;

/// <summary>One message in the Assistant panel.</summary>
public sealed record ChatMessageViewModel(string Role, string Text, string Meta)
{
    public bool IsOwner => Role == "owner";
    public bool IsAssistant => Role == "assistant";

    /// <summary>Written by Galley itself: a wake of the Assistant as the manager.</summary>
    public bool IsGalley => Role == Galley.Core.Assistant.Delegation.GalleyRole;

    /// <summary>Requests decided after this answer asked for them: shown under it, in their place in the conversation.</summary>
    public List<AssistantRequestViewModel> Requests { get; } = [];

    public bool HasRequests => Requests.Count > 0;
}

/// <summary>A request of the Assistant: waiting for the owner, or decided.</summary>
public sealed record AssistantRequestViewModel(AssistantRequestState State)
{
    public string Summary => State.Request.Summary;
    /// <summary>Everything of the request that will reach an agent: approving means approving this text, not only the summary.</summary>
    public string Details => string.Join("\n\n", new[]
    {
        State.Request.Action == AssistantAction.DraftTicket && !string.IsNullOrWhiteSpace(State.Request.Body) ? "Ticket text:\n" + State.Request.Body.Trim() : null,
        State.Request.Action == AssistantAction.DraftTicket && State.Request.Intent.Count > 0 ? "Intent:\n" + string.Join("\n", State.Request.Intent.Select(l => "• " + l)) : null,
        State.Request.Action == AssistantAction.SendBack && !string.IsNullOrWhiteSpace(State.Request.Note) ? "Note for the agent:\n" + State.Request.Note.Trim() : null,
        State.Request.Action == AssistantAction.SaveProjectMap && !string.IsNullOrWhiteSpace(State.Request.Body) ? "The map, as every agent of this project will get it:\n" + State.Request.Body.Trim() : null,
        State.Request.Action == AssistantAction.SetGoal
            ? "The goal:\n" + (State.Request.Body ?? "").Trim()
              + FormattableString.Invariant($"\n\nBudget for all of it: ${State.Request.BudgetUsd ?? 0:0.00}.")
              + "\nWhile the goal is active the manager proposes one plan after another and Galley approves and starts them without you, inside this budget. "
              + "Merges, rounds and the day's budget are held as always; a plan that asks for new commands for agents still waits for you. You can end the goal on the project at any time."
            : null,
        State.Request.Action == AssistantAction.SetProjectCommands
            ? "Commands Galley will run on this machine in every new worktree of the project:\n"
              + string.Join("\n", new[] { State.Request.Setup is { } s ? $"setup (before the agent): {s}" : null, State.Request.Check is { } c ? $"check (after the agent): {c}" : null }.Where(l => l is not null))
            : null,
    }.Where(part => part is not null));
    public bool HasDetails => Details.Length > 0;
    public bool IsPending => State.IsPending;
    public string StatusText => State.Decision switch
    {
        null => "",
        { Approved: true, DecidedBy: "delegated" } d => "Done without asking · " + d.Outcome,
        { Approved: true } d => "Approved · " + d.Outcome,
        _ => "Rejected",
    };
}

/// <summary>
/// The Assistant panel: a conversation that runs as <c>galley ask</c> in the background, and the
/// Assistant's requests, which happen only when the owner approves them here.
/// </summary>
public sealed partial class MainWindowViewModel
{
    /// <summary>An answer that has not come within this time is not waited for any more.</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(5);

    private readonly AssistantProjection _assistant = new();
    private string _assistantKey = "";

    [ObservableProperty] public partial bool IsAssistantOpen { get; set; }
    [ObservableProperty] public partial string? ConversationId { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendToAssistant))]
    public partial string AssistantInput { get; set; } = "";

    [ObservableProperty] public partial string AssistantModel { get; set; } = "";

    /// <summary>The agent the Assistant runs on. On Cursor it is held by rules and a watch, not by having no other tools (see the README).</summary>
    [ObservableProperty] public partial string AssistantAgent { get; set; } = AgentNames.ClaudeCode;

    public const double AssistantWidthDefault = 380, AssistantWidthMin = 300, AssistantWidthMax = 900;

    /// <summary>Width of the Assistant panel; the owner drags its left edge, and the width is remembered in projects.json.</summary>
    [ObservableProperty] public partial double AssistantWidth { get; set; } = AssistantWidthDefault;

    private bool _assistantWidthLoaded;

    /// <summary>Dragging the panel's edge: wider to the left, within sensible limits.</summary>
    /// <param name="windowWidth">The window's width, when known: the panel leaves room for the screen beside it.</param>
    public void ResizeAssistant(double delta, double? windowWidth = null)
    {
        var most = windowWidth is { } window ? Math.Clamp(window - ContentWidthMin, AssistantWidthMin, AssistantWidthMax) : AssistantWidthMax;
        AssistantWidth = Math.Clamp(AssistantWidth - delta, AssistantWidthMin, most);
    }

    /// <summary>What is left for the screen next to the Assistant panel, at least.</summary>
    private const double ContentWidthMin = 480;

    /// <summary>The drag ended: remember the width.</summary>
    public async Task SaveAssistantWidthAsync()
    {
        try
        {
            var config = await GalleyConfig.LoadAsync(_configPath);
            config = config with { AssistantWidth = (int)Math.Round(AssistantWidth) };
            await config.SaveAsync(_configPath);
            _config = config;
        }
        catch (IOException)
        {
            // the width is a convenience; it stays as dragged for this session
        }
    }

    /// <summary>Takes the remembered width once, when the settings are first read.</summary>
    private void LoadAssistantWidth()
    {
        if (!_assistantWidthLoaded && _config.AssistantWidth is { } width)
        {
            AssistantWidth = Math.Clamp(width, AssistantWidthMin, AssistantWidthMax);
        }

        _assistantWidthLoaded = true;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSendToAssistant))]
    public partial bool IsAssistantThinking { get; set; }

    public string AssistantModelPlaceholder => "model: " + Galley.Core.Assistant.AssistantDefaults.Model;

    public ObservableCollection<ChatMessageViewModel> AssistantMessages { get; } = [];
    public ObservableCollection<AssistantRequestViewModel> AssistantRequests { get; } = [];

    /// <summary>
    /// The requests shown below the conversation: those still waiting for the owner, and a decided one whose answer
    /// has not come yet. A decided request stands under the answer that asked for it (<see cref="ChatMessageViewModel.Requests"/>),
    /// so old ones do not pile up under the latest message.
    /// </summary>
    public ObservableCollection<AssistantRequestViewModel> AssistantRequestsAtEnd { get; } = [];

    public bool CanSendToAssistant => !IsAssistantThinking && (!string.IsNullOrWhiteSpace(AssistantInput) || HasAttachments);

    /// <summary>Raised when the conversation got a new message (the view scrolls to it).</summary>
    public event EventHandler? AssistantChanged;

    [RelayCommand]
    private void ToggleAssistant()
    {
        IsAssistantOpen = !IsAssistantOpen;
        if (IsAssistantOpen && ConversationId is null)
        {
            ConversationId = _assistant.Latest?.Id; // continue where the owner left off
        }

        RefreshAssistant();
    }

    [RelayCommand]
    private void SendToAssistant()
    {
        if (!CanSendToAssistant)
        {
            return;
        }

        ConversationId ??= AssistantProjection.NewConversationId();
        var message = MessageWithAttachments(ConversationId);
        _launcher.StartAsk(
            new AskLaunchRequest
            {
                ConversationId = ConversationId,
                Message = message,
                Model = string.IsNullOrWhiteSpace(AssistantModel) ? null : AssistantModel.Trim(),
                Agent = AssistantAgent == AgentNames.ClaudeCode ? null : AssistantAgent,
                BudgetUsd = _config.AssistantBudgetUsd > 0 ? _config.AssistantBudgetUsd : null,
            },
            reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
        AssistantInput = "";
        IsAssistantThinking = true; // until the answer shows up in the log
    }

    /// <summary>Approving is the owner's confirmation: the action is carried out now, and recorded.</summary>
    [RelayCommand]
    private Task ApproveRequest(AssistantRequestViewModel? request) =>
        request is null || IsBusy || _assistant.Request(request.State.Request.RequestId) is not { IsPending: true } // decided meanwhile, or a second click
            ? Task.CompletedTask
            : RunActionAsync(async () =>
    {
        // An action that cannot be done throws: nothing is recorded, and the request keeps waiting to be approved again or rejected.
        var outcome = await CarryOutAsync(request.State.Request);
        await _eventLog.AppendAsync(new AssistantRequestDecided { RunId = request.State.Request.RunId, RequestId = request.State.Request.RequestId, Approved = true, DecidedBy = "desktop", Outcome = outcome });
        StatusText = outcome;
    });

    [RelayCommand]
    private Task RejectRequest(AssistantRequestViewModel? request) =>
        request is null || IsBusy || _assistant.Request(request.State.Request.RequestId) is not { IsPending: true } // carried out or decided meanwhile: it stays what it was
            ? Task.CompletedTask
            : RunActionAsync(() => _eventLog.AppendAsync(new AssistantRequestDecided { RunId = request.State.Request.RunId, RequestId = request.State.Request.RequestId, Approved = false, DecidedBy = "desktop" }));

    /// <param name="delegated">Carried out without the owner's approval, because he delegated this kind of action.</param>
    private async Task<string> CarryOutAsync(AssistantRequested request, bool delegated = false)
    {
        var project = Projects.FirstOrDefault(p => p.IsRegistered && request.Project is not null && ProjectPaths.Same(p.Path, request.Project));
        PlanItem Item() => project?.Items.FirstOrDefault(i => i.TicketId == request.TicketId)
            ?? throw new InvalidOperationException($"{request.TicketId} is not in the plan any more.");

        switch (request.Action)
        {
            case AssistantAction.DraftTicket:
                var id = await TicketWriter.WriteAsync(Required(project).Path, request.Title ?? "(untitled)", request.Intent, request.Body, request.TicketId);
                _lastBacklogLoad = DateTimeOffset.MinValue;
                return $"Added ticket {id}.";

            case AssistantAction.SaveProjectMap:
                await ProjectMap.WriteAsync(Required(project).Path, request.Body ?? "");
                OnPropertyChanged(nameof(MapButtonText));
                OnPropertyChanged(nameof(MapButtonTip));
                return $"Saved to {ProjectMap.RelativePath}; runs and reviews started from now on get it.";

            case AssistantAction.SetProjectCommands:
                return await SetProjectCommandsAsync(Required(project), request.Setup, request.Check);

            case AssistantAction.SetGoal:
                return await SetGoalAsync(Required(project), request.Body, request.BudgetUsd);

            case AssistantAction.StartRun:
            {
                var p = Required(project);
                var item = Item();
                if (item is not { SourcePath: { } path } || item.State == TicketState.Running)
                {
                    throw new InvalidOperationException($"{item.TicketId} cannot start now.");
                }

                if (IsStarting(p.Path, item))
                {
                    throw new InvalidOperationException($"{item.TicketId} is being started already.");
                }

                var profile = _config.FindProfile(request.Profile ?? p.Config?.Profile); // none named: the project's default
                if (profile is null && request.Profile is { } gone)
                {
                    throw new InvalidOperationException($"The agent profile \"{gone}\" does not exist any more.");
                }

                var budget = profile?.BudgetUsd ?? RunBudgetOrOpen(p.Config);
                var agent = request.Agent ?? profile?.Agent ?? p.Config!.Agent ?? AgentNames.ClaudeCode;
                var model = request.Model ?? (profile is null ? p.Config!.Model : profile.ModelFor(agent)); // --agent replaces the profile's model too
                var reviewAgent = (profile?.ReviewModel is null ? null : profile.ReviewAgent) ?? p.Config!.ReviewAgent ?? AgentNames.ClaudeCode;
                var reviewModel = IntentReview.ReviewerModel(model, profile?.ReviewModel ?? p.Config!.ReviewModel, reviewAgent) ?? IntentReview.Off;
                var planned = DailyBudget.Planned(budget, agent, reviewModel == IntentReview.Off ? null : reviewAgent);
                var start = new LaunchRequest
                {
                    TicketPath = path, ProjectPath = p.Path, Agent = agent, Model = model, ReviewAgent = reviewAgent, ReviewModel = reviewModel,
                    BudgetUsd = budget, Allow = p.Config!.Allow, Profile = profile?.Name,
                };
                var open = start.BudgetUsd == 0; // no amount of its own: it takes what is left of the day
                if ((BudgetRefusal(planned) ?? (open && DailyBudget.Planned(1m, agent, reviewModel == IntentReview.Off ? null : reviewAgent) > 0 ? NothingLeftToday() : null)) is { } hold)
                {
                    // Approved, and today's budget does not cover it: it waits like anything else the owner asked for.
                    return await HoldAsync(p, "run", item.TicketId, item.TicketId, ProcessRunLauncher.BuildArguments(start), planned, openBudget: open, hold, heldBy: "assistant");
                }

                _launcher.Start(start, StartFailed(p.Path, item.TicketId));
                MarkStarting(p.Path, item);
                return $"Started {item.TicketId}.";
            }

            case AssistantAction.StopRun:
                await _eventLog.AppendAsync(new StopRequested { RunId = request.TargetRunId!, RequestedBy = "assistant" });
                return $"Asked {request.TicketId} to stop.";

            case AssistantAction.SendBack:
            {
                var p = Required(project);
                var item = Item();
                if (item is not { SourcePath: { } path, LatestRun: { WorktreePath: not null } run })
                {
                    throw new InvalidOperationException($"{item.TicketId} cannot be sent back now.");
                }

                if (item.State == TicketState.Running)
                {
                    throw new InvalidOperationException($"{item.TicketId} is running; two agents cannot share a worktree.");
                }

                if (IsStarting(p.Path, item))
                {
                    throw new InvalidOperationException($"A run of {item.TicketId} is being started; two agents cannot share a worktree.");
                }

                var sendBackReviewAgent = p.Config!.ReviewAgent ?? AgentNames.ClaudeCode;
                var reviewed = IntentReview.ReviewerModel(run.RequestedModel, p.Config.ReviewModel, sendBackReviewAgent) is not null;
                var budget = _config.FindProfile(run.Profile)?.BudgetUsd ?? RunBudgetOrOpen(p.Config);
                var planned = DailyBudget.Planned(budget, run.Agent, reviewed ? sendBackReviewAgent : null);
                var conflicts = _pullRequestStatus.GetValueOrDefault(Key(p.Path, item.TicketId))?.HasConflicts == true;
                var round = new LaunchRequest
                {
                    TicketPath = path, ProjectPath = p.Path, Agent = run.Agent, Model = run.RequestedModel,
                    BudgetUsd = budget, Allow = p.Config.Allow,
                    ContinueRunId = run.RunId, Note = request.Note, MergeBase = conflicts,
                };
                var open = round.BudgetUsd == 0;
                if ((BudgetRefusal(planned) ?? (open && DailyBudget.Planned(1m, run.Agent, reviewed ? sendBackReviewAgent : null) > 0 ? NothingLeftToday() : null)) is { } hold)
                {
                    // Nothing is recorded as sent back yet: that happens when the round really starts.
                    return await HoldAsync(p, "round", item.TicketId, $"{item.TicketId} round {run.Round + 1}", ProcessRunLauncher.BuildArguments(round),
                        planned, openBudget: open, hold, sendBack: true, note: request.Note, heldBy: "assistant");
                }

                var decidedAt = DateTimeOffset.UtcNow; // before the round starts, so the decision belongs to the run it judged
                Launch(() => _launcher.Start(round, StartFailed(p.Path, item.TicketId)));
                MarkStarting(p.Path, item);
                await _review.RecordSendBackAsync(item, request.Note, decidedBy: "assistant", at: decidedAt);
                return $"Sent {item.TicketId} back for round {run.Round + 1}.";
            }

            case AssistantAction.OpenPullRequest:
                var pr = await _review.OpenPullRequestAsync(Item());
                return $"Opened pull request #{pr.Number}.";

            case AssistantAction.Merge:
            {
                var p = Required(project);
                var item = Item();
                // The same gate whether the owner approved the request or delegated merging: the Assistant has no "merge anyway".
                if (await MergeGate.RefusalAsync(item, p.Config?.Protected, _pullRequests, ReadChanges, _config.Delegate.MergeUnchecked) is { } refusal)
                {
                    throw new InvalidOperationException($"{item.TicketId} was not merged at the Assistant's request: {refusal.Reason} You can still merge it yourself on the ticket.");
                }

                await _review.MergeAsync(item, p.Config?.MergeMethod ?? "merge", decidedBy: "assistant",
                    note: delegated ? "Merged by the Assistant on its own: reviewed with no open finding, checks passed." : "Asked for by the Assistant, approved by the owner.");
                _lastPullRequestSync = DateTimeOffset.MinValue;
                return $"Merged pull request #{item.PullRequestNumber} of {item.TicketId}.";
            }

            case AssistantAction.StartRetro:
            {
                var p = Required(project);
                var retro = new RetroLaunchRequest { ProjectPath = p.Path, Agent = AgentNames.ClaudeCode, Model = DefaultRetroModel(AgentNames.ClaudeCode), BudgetUsd = 2.00m };
                var planned = DailyBudget.Planned(retro.BudgetUsd, retro.Agent, null);
                if (BudgetRefusal(planned) is { } hold)
                {
                    return await HoldAsync(p, "retro", null, $"Retro of {p.Name}", retro.Arguments, planned, openBudget: false, hold, heldBy: "assistant");
                }

                _launcher.StartRetro(retro, reason => Avalonia.Threading.Dispatcher.UIThread.Post(() => StatusText = reason));
                return "Started the retro.";
            }

            default:
                throw new InvalidOperationException($"Unknown action {request.Action}.");
        }
    }

    private static ProjectViewModel Required(ProjectViewModel? project) =>
        project ?? throw new InvalidOperationException("The project is not registered in Galley any more.");

    private void RefreshAssistant()
    {
        var conversation = ConversationId is null ? null : _assistant.Find(ConversationId);
        IsAssistantThinking = conversation is { IsWaiting: true } && _now() - conversation.Messages[^1].OccurredAt < AnswerTimeout;

        // Requests that wait in another conversation (one Galley started itself, or an earlier chat) are shown here too:
        // the owner must not have to look for what waits for him.
        var elsewhere = _assistant.Conversations.Where(c => c != conversation).SelectMany(c => c.Requests).Where(r => r.IsPending).OrderBy(r => r.Request.OccurredAt).ToList();
        var key = (conversation is null ? ConversationId ?? "" : $"{conversation.Id}|{conversation.Messages.Count}|{string.Join(",", conversation.Requests.Select(r => r.IsPending))}")
            + "|" + string.Join(",", elsewhere.Select(r => r.Request.RequestId));
        OnPropertyChanged(nameof(HasManagerLog));
        OnPropertyChanged(nameof(HasAssistantHistory));
        if (key == _assistantKey)
        {
            return;
        }

        _assistantKey = key;
        SpeakNewAnswers(conversation);
        AssistantMessages.Clear();
        AssistantRequests.Clear();
        AssistantRequestsAtEnd.Clear();
        var messages = conversation?.Messages ?? [];
        var shown = new List<ChatMessageViewModel>();
        var ordered = messages.ToList();
        foreach (var message in ordered)
        {
            var meta = message.Role != "assistant" ? message.OccurredAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
                : $"{message.Model}{(message.CostUsd is { } c ? " · " + Money(c) : "")}";
            shown.Add(new ChatMessageViewModel(message.Role, message.Error is null ? message.Text : "Could not answer: " + message.Error, meta));
        }

        foreach (var request in (conversation?.Requests ?? []).Concat(elsewhere))
        {
            var card = new AssistantRequestViewModel(request);
            AssistantRequests.Add(card);

            // A request is made while the Assistant answers, so the answer that asked for it is the first one recorded after it.
            var answer = request.IsPending || conversation?.Requests.Contains(request) != true ? -1
                : ordered.FindIndex(m => m.Role == "assistant" && m.OccurredAt >= request.Request.OccurredAt);
            (answer < 0 ? (IList<AssistantRequestViewModel>)AssistantRequestsAtEnd : shown[answer].Requests).Add(card);
        }

        foreach (var message in shown)
        {
            AssistantMessages.Add(message);
        }

        AssistantChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Requests still waiting for the owner, in any conversation (shown as a badge on the header button).</summary>
    public int PendingAssistantRequests => _assistant.Conversations.Sum(c => c.Requests.Count(r => r.IsPending)) + PendingPlans.Count;

    public string AssistantButtonText => PendingAssistantRequests > 0 ? $"Assistant · {PendingAssistantRequests}" : "Assistant";
}
