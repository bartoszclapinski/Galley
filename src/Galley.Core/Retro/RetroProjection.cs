using Galley.Core.Events;
using Galley.Core.Projects;

namespace Galley.Core.Retro;

/// <summary>One retro as derived from its events.</summary>
public sealed record RetroSummary
{
    public required string RetroId { get; init; }
    public required string ProjectPath { get; init; }
    public required DateTimeOffset StartedAt { get; init; }
    public required RetroStarted Started { get; init; }
    public RetroFinished? Finished { get; init; }
    public IReadOnlyDictionary<string, RetroDecided> Decisions { get; init; } = new Dictionary<string, RetroDecided>();

    /// <summary>Proposals whose accepted change was taken back.</summary>
    public IReadOnlySet<string> Undone { get; init; } = new HashSet<string>();

    public bool IsRunning => Finished is null;
}

/// <summary>Builds retro summaries from the event log, next to <see cref="Runs.RunsProjection"/>.</summary>
public sealed class RetroProjection
{
    private readonly Dictionary<string, RetroSummary> _retros = [];

    public IReadOnlyCollection<RetroSummary> Retros => _retros.Values;

    public void Apply(StoredEvent stored)
    {
        switch (stored.Event)
        {
            case RetroStarted s:
                _retros[s.RunId] = new RetroSummary { RetroId = s.RunId, ProjectPath = s.ProjectPath, StartedAt = s.OccurredAt, Started = s };
                break;
            case RetroFinished f when _retros.TryGetValue(f.RunId, out var retro):
                _retros[f.RunId] = retro with { Finished = f };
                break;
            case RetroDecided d when _retros.TryGetValue(d.RunId, out var retro):
                _retros[d.RunId] = retro with { Decisions = new Dictionary<string, RetroDecided>(retro.Decisions) { [d.ProposalId] = d } };
                break;
            case RetroUndone u when _retros.TryGetValue(u.RunId, out var retro):
                _retros[u.RunId] = retro with { Undone = new HashSet<string>(retro.Undone) { u.ProposalId } };
                break;
        }
    }

    /// <summary>The project's latest retro (running or finished), if any.</summary>
    public RetroSummary? Latest(string projectPath) =>
        _retros.Values.Where(r => ProjectPaths.Same(r.ProjectPath, projectPath)).MaxBy(r => r.StartedAt);

    /// <summary>When the project's last finished retro started: later runs are new material for the next one.</summary>
    public DateTimeOffset? LastFinished(string projectPath) =>
        _retros.Values.Where(r => r.Finished is { Error: null } && ProjectPaths.Same(r.ProjectPath, projectPath))
            .Select(r => (DateTimeOffset?)r.StartedAt).Max();
}
