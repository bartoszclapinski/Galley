using Galley.Core.Events;

namespace Galley.Core.Assistant;

/// <summary>A request of the Assistant and, once decided, the owner's answer.</summary>
public sealed record AssistantRequestState(AssistantRequested Request, AssistantRequestDecided? Decision)
{
    public bool IsPending => Decision is null;
}

/// <summary>One conversation with the Assistant, derived from the log.</summary>
public sealed record Conversation(string Id)
{
    public List<AssistantMessage> Messages { get; } = [];
    public List<AssistantRequestState> Requests { get; } = [];

    /// <summary>The agent session to continue: the last answer's, when it came from the same agent.</summary>
    public string? SessionFor(string agent) =>
        Messages.LastOrDefault(m => m.Role == "assistant" && m.SessionId is not null && m.Error is null)
            is { } last && last.Agent == agent ? last.SessionId : null;

    /// <summary>The owner wrote and no answer has come yet.</summary>
    public bool IsWaiting => Messages.Count > 0 && Messages[^1].Role == "owner";

    public DateTimeOffset LastActivity =>
        Messages.Select(m => m.OccurredAt).Concat(Requests.Select(r => r.Request.OccurredAt)).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
}

public sealed class AssistantProjection
{
    private readonly Dictionary<string, Conversation> _conversations = [];
    private readonly Dictionary<string, (string ConversationId, int Index)> _requests = [];

    public IReadOnlyCollection<Conversation> Conversations => _conversations.Values;

    public Conversation? Find(string id) => _conversations.GetValueOrDefault(id);

    public Conversation? Latest => _conversations.Values.MaxBy(c => c.LastActivity);

    public void Apply(StoredEvent stored)
    {
        switch (stored.Event)
        {
            case AssistantMessage m:
                Get(m.RunId).Messages.Add(m);
                break;
            case AssistantRequested r:
                var conversation = Get(r.RunId);
                _requests[r.RequestId] = (r.RunId, conversation.Requests.Count);
                conversation.Requests.Add(new AssistantRequestState(r, null));
                break;
            case AssistantRequestDecided d when _requests.TryGetValue(d.RequestId, out var at):
                var list = _conversations[at.ConversationId].Requests;
                list[at.Index] = list[at.Index] with { Decision = d };
                break;
        }
    }

    public AssistantRequestState? Request(string requestId) =>
        _requests.TryGetValue(requestId, out var at) ? _conversations[at.ConversationId].Requests[at.Index] : null;

    private Conversation Get(string id) => _conversations.TryGetValue(id, out var c) ? c : _conversations[id] = new Conversation(id);

    public static string NewConversationId() => $"chat-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
}
