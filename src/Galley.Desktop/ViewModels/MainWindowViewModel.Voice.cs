using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Events;
using Galley.Speech;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// Speaking to the Assistant: hold the microphone button (or F8) and talk; on release the speech is recognised
/// locally and sent. "Tak" / "Approve" approves the only waiting request, unless it is a decision about work
/// (send back, pull request), which always takes a click.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly IVoice? _voice;
    private int _spokenMessages;
    private string? _spokenConversation;

    public bool HasVoice => _voice is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTalk), nameof(NeedsSpeechModel))]
    public partial bool IsDownloadingSpeechModel { get; set; }

    [ObservableProperty] public partial double SpeechModelProgress { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTalk), nameof(TalkButtonText))]
    public partial bool IsRecording { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTalk), nameof(TalkButtonText))]
    public partial bool IsTranscribing { get; set; }

    [ObservableProperty] public partial string VoiceStatus { get; set; } = "";

    /// <summary>Read the Assistant's answers aloud (off by default).</summary>
    [ObservableProperty] public partial bool ReadAnswersAloud { get; set; }

    public bool NeedsSpeechModel => _voice is { IsModelReady: false } && !IsDownloadingSpeechModel;

    public bool CanTalk => _voice is { IsModelReady: true } && !IsTranscribing && !IsDownloadingSpeechModel;

    public string TalkButtonText => IsRecording ? "● Listening… release to send" : IsTranscribing ? "Recognising…" : "🎤 Hold to talk (F8)";

    /// <summary>Downloads the speech model once, into Galley's home (about 1.6 GB).</summary>
    [RelayCommand]
    private async Task DownloadSpeechModel()
    {
        if (_voice is null || IsDownloadingSpeechModel)
        {
            return;
        }

        IsDownloadingSpeechModel = true;
        try
        {
            await _voice.DownloadModelAsync(new Progress<double>(p =>
            {
                SpeechModelProgress = p;
                VoiceStatus = $"Downloading the speech model… {p.ToString("P0", CultureInfo.InvariantCulture)}";
            }));
            VoiceStatus = "Speech model ready.";
            _ = _voice.WarmUpAsync();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException)
        {
            VoiceStatus = "Could not download the speech model: " + e.Message;
        }
        finally
        {
            IsDownloadingSpeechModel = false;
            OnPropertyChanged(nameof(NeedsSpeechModel));
            OnPropertyChanged(nameof(CanTalk));
        }
    }

    public void StartTalking()
    {
        if (!CanTalk || IsRecording)
        {
            return;
        }

        try
        {
            _voice!.StartRecording();
            IsRecording = true;
            _recordingSince = _now();
            VoiceStatus = "";
        }
        catch (Exception e) when (e is InvalidOperationException or NAudio.MmException)
        {
            VoiceStatus = "No microphone: " + e.Message;
        }
    }

    /// <summary>Hold-to-talk is for a sentence or two; a recording longer than this was not meant.</summary>
    private static readonly TimeSpan LongestRecording = TimeSpan.FromMinutes(2);

    private DateTimeOffset _recordingSince;

    /// <summary>
    /// Ends a recording whose release was missed (Galley lost the focus while the key or the button was held) and
    /// throws it away: nothing said after that was meant for the Assistant, so nothing is sent or approved.
    /// </summary>
    public void DiscardTalking(string why)
    {
        if (!IsRecording)
        {
            return;
        }

        IsRecording = false;
        try
        {
            _voice!.DiscardRecording();
        }
        catch (Exception e) when (e is InvalidOperationException or NAudio.MmException)
        {
            // the microphone is gone: nothing to discard
        }

        VoiceStatus = $"Recording stopped and not sent: {why}";
    }

    /// <summary>Called on the app's tick: a recording nothing ended is ended.</summary>
    public void EndOverlongRecording()
    {
        if (IsRecording && _now() - _recordingSince > LongestRecording)
        {
            DiscardTalking($"it ran longer than {LongestRecording.TotalMinutes:0} minutes.");
        }
    }

    public async Task StopTalkingAsync()
    {
        if (!IsRecording)
        {
            return;
        }

        IsRecording = false;
        IsTranscribing = true;
        string? text;
        try
        {
            text = await _voice!.StopAndTranscribeAsync();
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or NAudio.MmException)
        {
            VoiceStatus = "Could not recognise speech: " + e.Message;
            return;
        }
        finally
        {
            IsTranscribing = false;
        }

        if (text is null)
        {
            VoiceStatus = "Heard nothing.";
            return;
        }

        await HandleSpeechAsync(text);
    }

    /// <summary>The approval phrase approves the single waiting request (if it may be approved by voice); a lone "yes" only gets a hint; anything else is a message.</summary>
    public async Task HandleSpeechAsync(string text)
    {
        var conversation = ConversationId is null ? null : _assistant.Find(ConversationId);
        var pending = conversation?.Requests.Where(r => r.IsPending).ToList() ?? [];
        if (VoiceText.IsBareYes(text))
        {
            // One short word is what speech recognition makes up most easily: it never starts anything.
            VoiceStatus = pending.Count == 0 ? "Nothing waits for approval." : $"To approve by voice say {VoiceText.ApprovalPhrase}, or click Approve.";
            return;
        }

        if (VoiceText.IsApproval(text))
        {
            if (pending is [{ } only] && Galley.Core.Assistant.Delegation.ByVoice(only.Request.Action))
            {
                VoiceStatus = $"Approved by voice: {only.Request.Summary}";
                await ApproveRequestCommand.ExecuteAsync(AssistantRequests.FirstOrDefault(r => r.State.Request.RequestId == only.Request.RequestId)
                    ?? new AssistantRequestViewModel(only));
                return;
            }

            VoiceStatus = pending.Count == 0 ? "Nothing waits for approval."
                : pending.Count > 1 ? "Several requests wait; approve them with a click."
                : "Decisions about work (send back, pull request, merge) and changes to what agents are told need a click.";
            return;
        }

        AssistantInput = text;
        SendToAssistant();
        VoiceStatus = "";
    }

    /// <summary>Reads a new answer aloud when that is switched on.</summary>
    private void SpeakNewAnswers(Galley.Core.Assistant.Conversation? conversation)
    {
        var answers = conversation?.Messages.Where(m => m.Role == "assistant" && m.Error is null).ToList() ?? [];
        var sameConversation = conversation?.Id == _spokenConversation;
        if (_voice is not null && ReadAnswersAloud && sameConversation && answers.Count > _spokenMessages)
        {
            _voice.Speak(answers[^1].Text);
        }

        (_spokenConversation, _spokenMessages) = (conversation?.Id, answers.Count);
    }

    partial void OnIsAssistantOpenChanged(bool value)
    {
        if (value && ConversationId is null)
        {
            ConversationId = _assistant.Latest?.Id; // continue where the owner left off
        }

        if (value && _voice is { IsModelReady: true })
        {
            _ = _voice.WarmUpAsync(); // the first load of the model takes a few seconds
        }

        OnPropertyChanged(nameof(NeedsSpeechModel));
        OnPropertyChanged(nameof(CanTalk));
    }
}
