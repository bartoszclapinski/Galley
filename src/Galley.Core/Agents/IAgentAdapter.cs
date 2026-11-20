using Galley.Core.Events;

namespace Galley.Core.Agents;

/// <summary>What Galley asks an agent to do in one run.</summary>
public sealed record AgentRunRequest
{
    public required string RunId { get; init; }
    public required string Prompt { get; init; }
    public required string WorkingDirectory { get; init; }
    public string? Model { get; init; }
    public decimal? MaxBudgetUsd { get; init; }

    /// <summary>If set, the agent's native output is copied here line by line, unchanged.</summary>
    public string? NativeLogPath { get; init; }
}

/// <summary>
/// Runs one agent tool (Claude Code, Cursor...) and translates its native output into run events.
/// The core never knows which agent it talks to.
/// </summary>
public interface IAgentAdapter
{
    /// <summary>Short identifier, e.g. "claude-code".</summary>
    string Name { get; }

    /// <summary>
    /// Runs the agent and streams events until it finishes. The last event is always
    /// <see cref="RunFinished"/>. Cancelling the token stops the agent.
    /// </summary>
    IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, CancellationToken cancellationToken = default);
}
