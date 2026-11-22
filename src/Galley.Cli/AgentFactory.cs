using Galley.Agents.ClaudeCode;
using Galley.Agents.Cursor;
using Galley.Core.Agents;
using Galley.Core.Projects;

namespace Galley.Cli;

/// <summary>Creates the adapter for an agent name; the one place that knows every agent.</summary>
public static class AgentFactory
{
    public static IAgentAdapter Create(string name, GalleyConfig config, IReadOnlyList<string> extraTools) => name switch
    {
        AgentNames.Cursor => new CursorAdapter(new CursorOptions { ExecutablePath = config.CursorCli ?? "agent", AllowedTools = extraTools }),
        AgentNames.ClaudeCode => new ClaudeCodeAdapter(new ClaudeCodeOptions { AllowedTools = extraTools }),
        _ => throw new ArgumentException($"unknown agent '{name}' (known: {string.Join(", ", AgentNames.All)})"),
    };

    /// <summary>The agent tools' own session records of a working directory that exist on this computer (for cleaning up with the worktree).</summary>
    public static IReadOnlyList<string> SessionRecords(string workingDirectory) =>
        new[] { ClaudeCodeAdapter.SessionRecords(workingDirectory), CursorCli.SessionRecords(workingDirectory) }.Where(Directory.Exists).ToList();
}
