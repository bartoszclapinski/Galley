using Galley.Core.Events;

namespace Galley.Core.Agents;

/// <summary>The agents Galley can run, by adapter name.</summary>
public static class AgentNames
{
    public const string ClaudeCode = "claude-code";
    public const string Cursor = "cursor";

    public static readonly IReadOnlyList<string> All = [ClaudeCode, Cursor];

    /// <summary>Agents billed through a subscription plan that report no cost in USD.</summary>
    public static bool ReportsCost(string agent) => agent != Cursor;

    /// <summary>Longest a run may work when nothing else is set: agents that report no cost are limited by time instead of money.</summary>
    public static int? DefaultTimeLimitMinutes(string agent) => ReportsCost(agent) ? null : 20;
}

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

    /// <summary>The agent may only read (files, search); it cannot edit files or run commands.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>
    /// JSON Schema the agent's final answer must follow; the answer (JSON text) then comes in
    /// <see cref="RunFinished.Summary"/>.
    /// </summary>
    public string? OutputSchema { get; init; }

    /// <summary>
    /// The agent gets only the tools of these MCP servers (a Claude Code style config file with
    /// "mcpServers"), no file or shell tools: used for the Assistant, which works on Galley, not on code.
    /// </summary>
    public string? McpConfigPath { get; init; }

    /// <summary>
    /// With <see cref="McpConfigPath"/>: directories the agent may also read and search (never change), so the
    /// Assistant can look at the projects' code when it plans work. Empty = no file access at all.
    /// </summary>
    public IReadOnlyList<string> ReadableDirectories { get; init; } = [];

    /// <summary>Continue this earlier session of the agent (a conversation), instead of starting a new one.</summary>
    public string? ResumeSessionId { get; init; }

    /// <summary>
    /// A standing rule added to the agent's own instructions on every call, also when a session is continued
    /// (what the prompt said at the start of a long conversation fades). Claude Code only.
    /// </summary>
    public string? StandingRule { get; init; }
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
