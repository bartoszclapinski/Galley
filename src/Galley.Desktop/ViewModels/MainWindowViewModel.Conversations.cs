using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Assistant;

namespace Galley.Desktop.ViewModels;

/// <summary>One of the owner's earlier conversations with the Assistant, as the History list shows it.</summary>
public sealed record ConversationItem(string Id, string Title, string When, bool IsCurrent);

/// <summary>The owner's conversations: a fresh one, or back to an earlier one (the manager's wakes have their own log).</summary>
public sealed partial class MainWindowViewModel
{
    public ObservableCollection<ConversationItem> AssistantHistory { get; } = [];

    public bool HasAssistantHistory => _assistant.Conversations.Any(c => !Delegation.IsManager(c.Id) && c.Messages.Count > 0);

    /// <summary>An empty conversation: the next message starts a new agent session, without the earlier ones' history.</summary>
    [RelayCommand]
    private void NewConversation()
    {
        ConversationId = null;
        RefreshAssistant();
    }

    /// <summary>Fills the History list, newest first; called as it opens.</summary>
    [RelayCommand]
    private void LoadAssistantHistory()
    {
        AssistantHistory.Clear();
        foreach (var conversation in _assistant.Conversations
                     .Where(c => !Delegation.IsManager(c.Id) && c.Messages.Count > 0)
                     .OrderByDescending(c => c.LastActivity)
                     .Take(30))
        {
            var first = conversation.Messages.FirstOrDefault(m => m.Role == "owner")?.Text ?? conversation.Messages[0].Text;
            var title = string.Join(' ', first.Split((char[])['\r', '\n', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries));
            title = title.Length > 70 ? title[..69] + "…" : title;
            var when = conversation.LastActivity.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.InvariantCulture);
            AssistantHistory.Add(new ConversationItem(conversation.Id, title, conversation.Id == ConversationId ? when + " · open now" : when, conversation.Id == ConversationId));
        }
    }

    [RelayCommand]
    private void OpenConversation(ConversationItem? item)
    {
        if (item is null || _assistant.Find(item.Id) is null)
        {
            return;
        }

        ConversationId = item.Id;
        RefreshAssistant();
    }
}
