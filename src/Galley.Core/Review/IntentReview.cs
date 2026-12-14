using System.Text;
using System.Text.Json;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Tickets;

namespace Galley.Core.Review;

/// <summary>What a later round's reviewer is told about the rounds before it.</summary>
/// <param name="Round">The round being reviewed now (2 or more).</param>
/// <param name="Reviews">The reviews of the earlier rounds on this branch, oldest first.</param>
/// <param name="OwnerNote">What the owner wrote when he sent the work back for this round.</param>
/// <param name="PreviousCommit">Where the previous round ended, to show what this round changed.</param>
public sealed record EarlierRounds(int Round, IReadOnlyList<Galley.Core.Events.ReviewFinished> Reviews, string? OwnerNote = null, string? PreviousCommit = null)
{
    /// <summary>The changes since <see cref="PreviousCommit"/>; filled in when the review starts.</summary>
    public string? DiffSince { get; init; }

    /// <summary>Earlier findings the owner decided are not problems.</summary>
    public IReadOnlyList<string> Dismissed { get; init; } = [];
}

/// <summary>
/// The reviewer: a second agent on a different model, with read-only tools, that judges a run's
/// changes against the ticket's Intent, line by line. This class holds what it is asked and how its
/// answer is read; the agent itself runs through the usual adapter.
/// </summary>
public static class IntentReview
{
    /// <summary>Longer diffs are cut; the reviewer can read the files for the rest.</summary>
    public const int MaxDiffChars = 60_000;

    /// <summary>A review is skipped when less than this is left of the run's budget.</summary>
    public const decimal MinBudgetUsd = 0.05m;

    /// <summary>The value of <c>review_model</c> that turns reviews off for a project.</summary>
    public const string Off = "off";

    public const string Schema = """
        {"type":"object","properties":{
          "intent":{"type":"array","items":{"type":"object","properties":{
            "line":{"type":"integer","description":"number of the Intent line, starting at 1"},
            "status":{"type":"string","enum":["met","partly","missed"]},
            "reason":{"type":"string","description":"one sentence, pointing at the code"}},
            "required":["line","status","reason"]}},
          "findings":{"type":"array","items":{"type":"string"},"description":"problems that must be fixed before a merge; empty if none"},
          "notes":{"type":"array","items":{"type":"string"},"description":"remarks that do not block a merge; empty if none"},
          "summary":{"type":"string","description":"one or two sentences"}},
          "required":["intent","findings","notes","summary"]}
        """;

    /// <summary>
    /// The reviewer's model: the one set for the project, or else a strong model other than the author's, so the
    /// work is neither judged by the model that wrote it nor by a weaker one. Null means no review.
    /// </summary>
    public static string? ReviewerModel(string? authorModel, string? configured, string reviewAgent = AgentNames.ClaudeCode)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return string.Equals(configured.Trim(), Off, StringComparison.OrdinalIgnoreCase) ? null : configured.Trim();
        }

        var author = authorModel?.ToLowerInvariant() ?? "";
        if (reviewAgent == AgentNames.Cursor)
        {
            return author.Contains("opus") ? "claude-sonnet-5-thinking-high" : CursorDefaultReviewer;
        }

        // Opus reviews everything except its own work; that goes to the one stronger model.
        return author.Contains("opus") ? ClaudeReviewerOfOpus : "opus";
    }

    public const string ClaudeReviewerOfOpus = "claude-fable-5-2";

    /// <summary>The reviewer is critical, so on Cursor it defaults to a strong model, not a fast one.</summary>
    public const string CursorDefaultReviewer = "claude-opus-5-5-high";

    /// <summary>At most this many characters of the changes since the previous round are quoted; the full diff follows anyway.</summary>
    public const int MaxRoundDiffChars = 40_000;

    /// <summary>At most this many characters of the agent's report are quoted to the reviewer.</summary>
    public const int MaxReportChars = 8_000;

    public static string BuildPrompt(Ticket ticket, string diff, CheckFinished? check, string? instructions = null, IReadOnlyList<string>? protectedChanges = null,
        EarlierRounds? earlier = null, string? map = null, string? report = null)
    {
        var prompt = new StringBuilder()
            .AppendLine($"You are reviewing another agent's work on ticket {ticket.Id}: {ticket.Title}")
            .AppendLine("You can only read; do not try to change anything.")
            .AppendLine()
            .AppendLine("The ticket:")
            .AppendLine(ticket.Body.Trim())
            .AppendLine();

        if (ticket.Intent.Count > 0)
        {
            prompt.AppendLine("Intent lines to judge:");
            for (var i = 0; i < ticket.Intent.Count; i++)
            {
                prompt.AppendLine($"{i + 1}. {ticket.Intent[i]}");
            }

            prompt.AppendLine();
        }

        if (protectedChanges is { Count: > 0 })
        {
            prompt.AppendLine("The change touches protected files, which decide how work is checked or how agents behave:")
                .AppendLine(string.Join("\n", protectedChanges.Select(f => "- " + f)))
                .AppendLine("For each, say in the findings whether the ticket asks for that change. Removed or weakened tests and checks, and edits to the agents' instructions the ticket did not ask for, are findings.")
                .AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(instructions))
        {
            prompt.AppendLine($"The project's instructions for agents (from {ProjectInstructions.RelativePath}, given here in full); report breaches of them as findings:")
                .AppendLine(instructions.Trim())
                .AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(map))
        {
            ProjectMap.AppendTo(prompt, map);
            prompt.AppendLine();
        }

        if (check is not null)
        {
            prompt.AppendLine($"The project's check `{check.Command}` {(check.Passed ? "passed" : "FAILED")} after the agent finished.");
            if (!check.Passed && check.Output.Length > 0)
            {
                prompt.AppendLine("Its last output lines:").AppendLine("```").AppendLine(check.Output).AppendLine("```");
            }

            prompt.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(report))
        {
            // The pull request's description is made of this report: an Intent line about what the description says can be judged from it.
            var text = report.Trim();
            prompt.AppendLine("The agent's report when it finished. It goes into the pull request's description, which you cannot open; judge Intent lines about")
                .AppendLine("that description from this text. For everything else it is only the agent's claim: check the code.")
                .AppendLine("```").AppendLine(text.Length > MaxReportChars ? text[..MaxReportChars] + "\n[...]" : text).AppendLine("```")
                .AppendLine();
        }

        AppendEarlierRounds(prompt, earlier);

        var shown = diff.Length > MaxDiffChars ? diff[..MaxDiffChars] : diff;
        prompt.AppendLine("The changes on this branch compared with its base branch:")
            .AppendLine("```diff")
            .AppendLine(shown.TrimEnd())
            .AppendLine("```");
        if (shown.Length < diff.Length)
        {
            prompt.AppendLine($"(The diff was cut after {MaxDiffChars} characters; read the changed files for the rest.)");
        }

        prompt.AppendLine()
            .AppendLine("The working directory is this branch's checkout; read files when the diff alone is not enough.")
            .AppendLine("For every Intent line say: met (fully done, visible in the code), partly, or missed, with a one-sentence reason.")
            .AppendLine("Judge what the code does, not what the agent claims. Then look at the changes beyond the Intent and sort what you see into two lists:")
            .AppendLine("- findings: what must be fixed before this is merged. Behaviour that is wrong or broken on a path a user or the tests really take,")
            .AppendLine("  lost data, a security hole, a breach of the project's instructions, removed or weakened tests, unrelated or leftover files.")
            .AppendLine("  For a finding you can point at the code and say what goes wrong and when.")
            .AppendLine("Before you call anything a finding, try to disprove it: look for the guard, the check or the caller that makes it")
            .AppendLine("harmless. Report only what survives. When a signature, return value or behaviour changed, read the callers too,")
            .AppendLine("including code the diff did not touch: a caller that still passes or expects the old thing is a finding.")
            .AppendLine("- notes: everything else worth a sentence. Style, formatting and naming, small cleanups, an edge case you could not verify")
            .AppendLine("  or that no code path reaches today, ideas for later. Notes never send the work back; the owner reads them and decides.")
            .AppendLine("Every finding costs another round of work, so when in doubt it is a note. Leave a list empty when there is nothing for it. Do not invent problems.");

        if (ticket.Security)
        {
            prompt.AppendLine()
                .AppendLine("This ticket is marked security-sensitive. After the Intent, read the change the way an attacker would and go through this list.")
                .AppendLine("Each problem you can tie to a code path is a finding that starts with \"security:\" and says where it is and how it is used:")
                .AppendLine("- input from outside the program (requests, uploaded or parsed files, arguments, environment, other services) that reaches SQL,")
                .AppendLine("  a shell command, a file path, HTML, a template or a deserializer without being checked or escaped;")
                .AppendLine("- who may do what: a missing or wrong check of identity or permission, one user's data reachable by another, a check done")
                .AppendLine("  only in the user interface;")
                .AppendLine("- secrets: keys, tokens or passwords in the code, the repository, logs or error messages;")
                .AppendLine("- cryptography or randomness made by hand or weak for its purpose, secrets compared in a way that leaks timing;")
                .AppendLine("- a check that fails open: it throws or times out and the request goes through;")
                .AppendLine("- new dependencies, downloads, or code fetched and run from the network.")
                .AppendLine("Say in one note which points of the list you checked and found fine, so the owner sees it was done. A risk you cannot")
                .AppendLine("tie to a code path stays a note.");
        }

        return prompt.ToString().TrimEnd();
    }

    /// <summary>
    /// A later round is not reviewed from nothing: the reviewer gets what was said before, checks whether its
    /// findings were fixed and looks at what the round changed, instead of searching the whole change again for
    /// new small things (which is how a ticket goes round five times with every Intent line met).
    /// </summary>
    private static void AppendEarlierRounds(StringBuilder prompt, EarlierRounds? earlier)
    {
        var reviews = earlier?.Reviews.Where(r => r.Error is null).ToList() ?? [];
        if (earlier is null || reviews.Count == 0)
        {
            return;
        }

        var last = reviews[^1];
        var open = last.Intent.Where(v => v.Status != IntentStatus.Met).ToList();
        prompt.AppendLine($"This is round {earlier.Round} of the ticket. Earlier rounds were reviewed already.");
        var asked = last.Findings.Where(f => !earlier.Dismissed.Contains(f)).ToList();
        if (open.Count + asked.Count > 0)
        {
            prompt.AppendLine("What the last review asked to be fixed (the agent was sent back with this list):");
            var number = 0;
            foreach (var verdict in open)
            {
                prompt.AppendLine($"{++number}. Intent \"{verdict.Line}\": {verdict.Status.ToString().ToLowerInvariant()}. {verdict.Reason}".TrimEnd());
            }

            foreach (var finding in asked)
            {
                prompt.AppendLine($"{++number}. {finding}");
            }
        }
        else
        {
            prompt.AppendLine("The last review asked for no fix.");
        }

        if (!string.IsNullOrWhiteSpace(earlier.OwnerNote))
        {
            prompt.AppendLine("The owner's note when he sent the work back:").AppendLine(earlier.OwnerNote.Trim());
        }

        if (earlier.Dismissed.Count > 0)
        {
            prompt.AppendLine("Earlier findings the owner looked at and decided are not problems (do not raise them again, in any wording):");
            foreach (var dismissed in earlier.Dismissed.TakeLast(30))
            {
                prompt.AppendLine($"- {dismissed}");
            }
        }

        var notes = reviews.SelectMany(r => r.Notes).Distinct().TakeLast(30).ToList();
        if (notes.Count > 0)
        {
            prompt.AppendLine("Notes given in earlier reviews (the owner has read them and decides about them himself):");
            foreach (var note in notes)
            {
                prompt.AppendLine($"- {note}");
            }
        }

        prompt.AppendLine()
            .AppendLine("How to review this round:")
            .AppendLine("- First check each item of that list. One that is still not fixed goes into findings again, starting with \"Still open:\". Do not mention the fixed ones.")
            .AppendLine("- Then look at what this round changed and whether the fixes broke anything.")
            .AppendLine("- Code that earlier reviews went through and that has not changed since is accepted. Do not search it again for things to mention;")
            .AppendLine("  a new finding there needs a failure you can demonstrate, not a closer second look.")
            .AppendLine("- Do not repeat earlier notes.")
            .AppendLine();

        if (!string.IsNullOrWhiteSpace(earlier.DiffSince))
        {
            var round = earlier.DiffSince.Length > MaxRoundDiffChars ? earlier.DiffSince[..MaxRoundDiffChars] : earlier.DiffSince;
            prompt.AppendLine("What this round changed (compared with the end of the previous round):")
                .AppendLine("```diff")
                .AppendLine(round.TrimEnd())
                .AppendLine("```");
            if (round.Length < earlier.DiffSince.Length)
            {
                prompt.AppendLine($"(Cut after {MaxRoundDiffChars} characters.)");
            }

            prompt.AppendLine();
        }
    }

    /// <summary>
    /// Reads the reviewer's JSON answer. Agents without a structured-answer option may wrap the JSON in
    /// prose or a code fence; the outermost object is used then. Intent lines it skipped count as missed.
    /// </summary>
    public static ReviewFinished Parse(string runId, string agent, string? model, IReadOnlyList<string> intent, string json, decimal? costUsd)
    {
        try
        {
            using var doc = ParseObject(json);
            var root = doc.RootElement;

            var verdicts = new Dictionary<int, IntentVerdict>();
            if (root.TryGetProperty("intent", out var lines) && lines.ValueKind == JsonValueKind.Array)
            {
                foreach (var line in lines.EnumerateArray())
                {
                    if (line.TryGetProperty("line", out var number) && number.TryGetInt32(out var n) && n >= 1 && n <= intent.Count
                        && line.TryGetProperty("status", out var status) && ParseStatus(status.GetString()) is { } s)
                    {
                        verdicts[n] = new IntentVerdict
                        {
                            Line = intent[n - 1],
                            Status = s,
                            Reason = line.TryGetProperty("reason", out var reason) ? reason.GetString() : null,
                        };
                    }
                }
            }

            List<string> Strings(string name) => root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToList()
                : [];

            // An answer without the findings list is not a review that found nothing: it is not a review
            // (for example some other JSON object lifted out of an agent's prose).
            if (!root.TryGetProperty("findings", out var listed) || listed.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException("the answer has no list of findings");
            }

            var findings = Strings("findings");

            return new ReviewFinished
            {
                RunId = runId,
                Agent = agent,
                Model = model,
                CostUsd = costUsd,
                Intent = intent.Select((line, i) => verdicts.GetValueOrDefault(i + 1)
                    ?? new IntentVerdict { Line = line, Status = IntentStatus.Missed, Reason = "The reviewer did not judge this line." }).ToList(),
                Findings = findings,
                Notes = Strings("notes"),
                Summary = root.TryGetProperty("summary", out var summary) ? summary.GetString()?.Trim() : null,
            };
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            // Not JSON, or JSON with other kinds of values than asked for (an agent without a forced schema).
            return Failed(runId, agent, model, costUsd, "The reviewer's answer was not valid JSON.");
        }
    }

    private static JsonDocument ParseObject(string text)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            var (start, end) = (text.IndexOf('{'), text.LastIndexOf('}'));
            if (start < 0 || end <= start)
            {
                throw;
            }

            return JsonDocument.Parse(text[start..(end + 1)]);
        }
    }

    public static ReviewFinished Failed(string runId, string agent, string? model, decimal? costUsd, string error) =>
        new() { RunId = runId, Agent = agent, Model = model, CostUsd = costUsd, Error = error };

    private static IntentStatus? ParseStatus(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "met" => IntentStatus.Met,
        "partly" => IntentStatus.Partly,
        "missed" => IntentStatus.Missed,
        _ => null,
    };
}
