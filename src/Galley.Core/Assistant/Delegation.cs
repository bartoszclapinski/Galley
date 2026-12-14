using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Runs;

namespace Galley.Core.Assistant;

/// <summary>
/// What the Assistant may do without the owner's approval, and the message Galley wakes it with when a ticket
/// needs a decision. The owner switches each kind of action on by itself (projects.json, "delegate"); dropping,
/// permissions and limits cannot be switched on at all, and a merge only goes through <see cref="Galley.Core.Review.MergeGate"/>.
/// </summary>
public static class Delegation
{
    /// <summary>Rounds a ticket gets from the Assistant on its own when the owner set no round limit.</summary>
    public const int DefaultRoundCap = 3;

    /// <summary>Conversations Galley started itself (a wake) have ids that begin with this.</summary>
    public const string ManagerPrefix = "manager-";

    /// <summary>The role of a message Galley wrote itself, next to "owner" and "assistant".</summary>
    public const string GalleyRole = "galley";

    /// <summary>The last round the Assistant may send a ticket into on its own: the owner's round limit, else <see cref="DefaultRoundCap"/>.</summary>
    public static int RoundCap(GalleyConfig config) => config.RoundLimit > 0 ? config.RoundLimit : DefaultRoundCap;

    public static bool Allows(DelegateSettings settings, AssistantAction action) => action switch
    {
        AssistantAction.DraftTicket => settings.DraftTicket,
        AssistantAction.StartRun => settings.StartRun,
        AssistantAction.StopRun => settings.StopRun,
        AssistantAction.SendBack => settings.SendBack,
        AssistantAction.OpenPullRequest => settings.OpenPr,
        AssistantAction.Merge => settings.Merge, // and then only what MergeGate lets through
        _ => false, // a retro, the project's map, its commands and its goal stay with the owner
    };

    /// <summary>
    /// The request is carried out without the owner: its kind is delegated and, for a send back, the ticket has
    /// rounds left (<paramref name="round"/> is the round its latest run was).
    /// </summary>
    /// <param name="delegatedStarts">For a start: how often the ticket was started for the Assistant lately (<see cref="DelegatedStarts"/>).</param>
    public static bool ActsAlone(GalleyConfig config, AssistantAction action, int? round = null, int delegatedStarts = 0) =>
        Allows(config.Delegate, action)
        && (action != AssistantAction.SendBack || (round ?? 1) < RoundCap(config))
        && (action != AssistantAction.StartRun || delegatedStarts < StartCap);

    /// <summary>Starts of one ticket the Assistant gets on its own within <see cref="StartCapWindow"/>; the next one is the owner's decision.</summary>
    public const int StartCap = 2;

    public static readonly TimeSpan StartCapWindow = TimeSpan.FromHours(24);

    /// <summary>How often a ticket was started for the Assistant without the owner within <see cref="StartCapWindow"/>.</summary>
    public static int DelegatedStarts(IEnumerable<AssistantRequestState> requests, string? projectPath, string? ticketId, DateTimeOffset now) =>
        projectPath is null || ticketId is null
            ? 0
            : requests.Count(r => r.Request.Action == AssistantAction.StartRun
                && r.Decision is { Approved: true, DecidedBy: "delegated" } decision && now - decision.OccurredAt < StartCapWindow
                && string.Equals(r.Request.TicketId, ticketId, StringComparison.OrdinalIgnoreCase)
                && r.Request.Project is { } path && ProjectPaths.Same(path, projectPath));

    /// <summary>
    /// What the approval phrase may approve: a named list, so a new kind of action needs a click until someone
    /// decides otherwise. Decisions about work (send back, pull request, merge) and what agents are told (the
    /// project's map) are not on it.
    /// </summary>
    public static bool ByVoice(AssistantAction action) =>
        action is AssistantAction.DraftTicket or AssistantAction.StartRun or AssistantAction.StopRun or AssistantAction.StartRetro;

    /// <summary>Two or three lines for the Assistant: what happens at once, what waits, what is never its.</summary>
    public static string Describe(GalleyConfig config)
    {
        var names = new (AssistantAction Action, string Name)[]
        {
            (AssistantAction.StartRun, $"starting a run (one ticket at most {StartCap} times a day)"),
            (AssistantAction.SendBack, $"sending a ticket back (while its latest run is below round {RoundCap(config)})"),
            (AssistantAction.OpenPullRequest, "opening a pull request"),
            (AssistantAction.Merge, "merging a pull request"),
            (AssistantAction.DraftTicket, "adding a ticket"),
            (AssistantAction.StopRun, "stopping a run"),
        };
        var alone = names.Where(n => Allows(config.Delegate, n.Action)).Select(n => n.Name).ToList();
        var waits = names.Where(n => !Allows(config.Delegate, n.Action)).Select(n => n.Action == AssistantAction.SendBack ? "sending a ticket back" : n.Action == AssistantAction.StartRun ? "starting a run" : n.Name)
            .Concat(["a retro", "the project's map", "the project's setup and check commands", "a plan (unless the project has a goal: then your plans inside it are approved by Galley)", "a goal"]).ToList();
        const string MergeRule = "\nA merge you ask for is refused, delegated or not, unless the latest run was reviewed with the intent met and no open finding, "
            + "the checks passed, nothing conflicts and no protected file is changed; merging despite any of these is the owner's own click.";
        return (alone.Count == 0
                ? "The owner delegated nothing: every request waits for his approval."
                : $"Delegated to you (these happen at once when you ask, without the owner): {string.Join("; ", alone)}.")
            + $"\nStill waiting for his approval: {string.Join("; ", waits)}."
            + MergeRule
            + (config.Delegate.MergeUnchecked
                ? "\nWork that nothing could check (no check command, no checks on GitHub) is merged on a clean review alone: the owner switched that on."
                : "\nWork that nothing checked (no check command, no checks on GitHub) is refused too: the owner merges that himself.")
            + "\nNever yours: dropping, permissions, limits.";
    }

    /// <summary>The key a wake for a ticket's pull request is remembered under, next to the run ids of ordinary wakes.</summary>
    public static string PullRequestWakeKey(string runId) => "pr:" + runId;

    /// <summary>The tickets of a project the Assistant has not been woken for yet: the latest run finished or failed, and nobody decided.</summary>
    public static IReadOnlyList<PlanItem> Due(IEnumerable<PlanItem> items, IReadOnlySet<string> wokenFor) =>
        [.. items.Where(i => i is { State: TicketState.NeedsYou or TicketState.Failed, LatestRun: { } run } && !wokenFor.Contains(run.RunId))
            .OrderBy(i => i.TicketId, StringComparer.Ordinal)];

    /// <summary>The conversation Galley wakes the Assistant in: one per project and day, so its memory stays short and cheap.</summary>
    public static string ManagerConversationId(string projectName, DateTimeOffset now)
    {
        var slug = new string([.. projectName.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-')]).Trim('-');
        return $"{ManagerPrefix}{now.ToLocalTime():yyyyMMdd}-{(slug.Length == 0 ? "project" : slug)}";
    }

    public static bool IsManager(string conversationId) => conversationId.StartsWith(ManagerPrefix, StringComparison.Ordinal);

    /// <summary>What Galley says when it wakes the Assistant for <paramref name="due"/>.</summary>
    /// <param name="pullRequests">Tickets whose pull request is ready for a decision (its checks finished), with its state on GitHub.</param>
    public static string WakeMessage(string projectName, IReadOnlyList<PlanItem> due, GalleyConfig config, IReadOnlyList<(PlanItem Item, Git.PullRequestStatus Status)>? pullRequests = null)
    {
        var ready = (pullRequests ?? []).Select(p =>
            $"- {p.Item.TicketId} \"{p.Item.Title}\": {p.Status.Describe(p.Item.PullRequestNumber ?? 0)}"
            + (p.Item.LatestRun is { Review: { Error: null } } run ? $" Review: {run.OpenFindings.Count} open finding(s)." : " No review."));
        var lines = due.Select(item =>
        {
            var run = item.LatestRun!;
            var what = item.State == TicketState.Failed
                ? $"the run failed (round {run.Round}){(run.Error is { } error ? ": " + error.ReplaceLineEndings(" ") : "")}"
                : $"the run finished (round {run.Round})"
                    + (run.Check is { } check ? $", check {(check.Passed ? "passed" : "FAILED")}" : "")
                    + (run.Review is { Error: null } review ? $", review: {run.OpenFindings.Count} open finding(s), {review.Notes.Count} note(s)" : ", no review");
            return $"- {item.TicketId} \"{item.Title}\": {what}";
        });

        return $"""
            (Galley wrote this by itself, not the owner: he made you the manager of his agents.)
            In {projectName} these tickets need a decision:
            {string.Join("\n", lines.Concat(ready))}

            Read each with galley_ticket, then take the next step yourself:
            - a pull request whose checks passed, reviewed with no open finding: merge it with request_merge;
              one that conflicts or whose check failed: send it back with a note (a conflict: ask to resolve it);
            - the work meets the intent, the check passed and no finding is a real problem: open the pull request;
            - a finding is a real problem, or the check failed: send it back with a note that names exactly what to fix
              (notes of the reviewer do not block and are not a reason to send back);
            - a run failed: start it again when the error looks passing (a timeout, a tool that did not answer);
            - a ticket is stuck (it failed the same way twice, or it came back with the same finding or the same unmet
              intent line after a round of fixes): do not repeat what was tried. Read its runs, name the cause in one
              sentence, and make one move: when the model looks too weak for it and a stronger one exists, start it
              again on that model (request_start_run with the model); when the note of the last send back did not
              say exactly what to fix and a round is left, send it back once with a note that does. When the ticket
              itself is wrong (an intent line the description contradicts, work that needs a command the agents may
              not run, a ticket too big for one run), nothing you start will fix it: leave it and say what to change.
              Galley gives you two starts of your own per ticket a day; past that it is the owner's.
              A stuck ticket of a plan holds up every ticket after it, so say that when you leave one.
            {Delegation.Describe(config)}
            Ask only for what the ticket needs now; do not start other work. End with one line per ticket: what you did
            or what the owner has to look at, and why.
            """;
    }
}
