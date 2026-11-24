using System.Text.RegularExpressions;

namespace Galley.Core.Agents;

/// <summary>A model an agent can run on, and the effort levels it can be asked for ("" = the model's default).</summary>
/// <param name="Name">The name the agent itself gives the model (e.g. "Codex 5.3"), when it gives one.</param>
public sealed record ModelChoice(string Id, IReadOnlyList<string> Efforts, string? Name = null);

/// <summary>
/// Which models each agent offers, and how a model and an effort level become the one string Galley keeps
/// everywhere a model is named (settings, events, the command line):
/// Claude Code takes the effort as a flag, so Galley writes <c>model@effort</c> (e.g. <c>claude-opus-5-5@high</c>);
/// Cursor has the effort in the model's own id (e.g. <c>claude-opus-5-5-high</c>), as its CLI lists them.
/// </summary>
public static partial class ModelCatalog
{
    public static readonly IReadOnlyList<string> ClaudeEfforts = ["", "low", "medium", "high", "xhigh", "max"];

    /// <summary>
    /// Claude Code cannot list its models, so the ones its own model picker offers are named here, in its order
    /// (each id checked with a real call, 2026-11-21). More can be added in projects.json ("models"), any other
    /// id or alias can still be typed, and models used before are remembered from the event log.
    /// </summary>
    public static IReadOnlyList<ModelChoice> ClaudeCode { get; } =
    [
        new("claude-opus-5-5", ClaudeEfforts),
        new("claude-fable-5-2", ClaudeEfforts),
        new("claude-sonnet-5-5", ClaudeEfforts),
        new("claude-haiku-5-5", ClaudeEfforts),
        new("claude-fable-5-1", ClaudeEfforts),
        new("claude-haiku-4-5", ClaudeEfforts),
        new("claude-sonnet-5", ClaudeEfforts),
        new("claude-opus-5", ClaudeEfforts),
        new("claude-fable-5", ClaudeEfforts),
        new("claude-opus-4-8", ClaudeEfforts),
        new("claude-opus-4-7", ClaudeEfforts),
        new("claude-opus-4-6", ClaudeEfforts),
        new("claude-sonnet-4-6", ClaudeEfforts),
    ];

    /// <summary>Reads the Cursor CLI's model list ("id - Name" lines) and groups ids that differ only in effort.</summary>
    public static IReadOnlyList<ModelChoice> ParseCursor(string listOutput)
    {
        var models = new List<(string Base, List<string> Efforts, List<string> Names)>();
        foreach (var line in listOutput.Split('\n'))
        {
            var separator = line.IndexOf(" - ", StringComparison.Ordinal);
            var id = separator > 0 ? line[..separator].Trim() : "";
            if (id.Length == 0 || id.Contains(' '))
            {
                continue; // headings and blank lines
            }

            var (model, effort) = SplitCursor(id);
            var known = models.FirstOrDefault(m => m.Base == model);
            if (known.Base is null)
            {
                models.Add(known = (model, [], []));
            }

            if (!known.Efforts.Contains(effort))
            {
                known.Efforts.Add(effort);
                known.Names.Add(line[(separator + 3)..]);
            }
        }

        return models.Select(m => new ModelChoice(m.Base, m.Efforts, CursorName(m.Names))).ToList();
    }

    /// <summary>
    /// One name for a model from the names of its variants ("Codex 5.3 Low", "Codex 5.3 High Fast" → "Codex 5.3"):
    /// the words they all start with, without the words that only say the effort. A note in brackets that every
    /// variant carries (e.g. "(NO ZDR)") is kept; "(current)" and "(default)" are not.
    /// </summary>
    private static string? CursorName(IReadOnlyList<string> variantNames)
    {
        var notes = new List<string>();
        var words = variantNames.Select(name =>
        {
            name = new string(name.Where(c => !char.IsControl(c) && c != '\u200B').ToArray()).Trim();
            var note = TrailingNote().Match(name);
            notes.Add(note.Success ? note.Groups[1].Value : "");
            return (note.Success ? name[..note.Index] : name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        }).ToList();

        var common = words[0].ToList();
        foreach (var other in words.Skip(1))
        {
            common = common.TakeWhile((word, i) => i < other.Length && other[i] == word).ToList();
        }

        while (common.Count > 1 && EffortWords.Contains(common[^1]))
        {
            common.RemoveAt(common.Count - 1);
        }

        if (common.Count == 0)
        {
            return null;
        }

        var shared = notes.Distinct().Count() == 1 && notes[0] is not ("" or "current" or "default") ? $" ({notes[0]})" : "";
        return string.Join(' ', common) + shared;
    }

    private static readonly HashSet<string> EffortWords = new(StringComparer.OrdinalIgnoreCase) { "None", "Minimal", "Low", "Medium", "High", "Extra", "Max", "Fast", "Thinking" };

    [GeneratedRegex(@"\s*\(([^()]*)\)\s*$")]
    private static partial Regex TrailingNote();

    /// <summary>The one string for a model and an effort, as the agent's adapter expects it.</summary>
    public static string Compose(string agent, string model, string effort)
    {
        (model, effort) = (model.Trim(), effort.Trim());
        return effort.Length == 0 ? model
            : agent == AgentNames.Cursor ? $"{model}-{effort}"
            : $"{model}@{effort}";
    }

    /// <summary>The model and the effort in a stored string; for Cursor only efforts its CLI listed are told apart.</summary>
    public static (string Model, string Effort) Decompose(string agent, string? spec, IReadOnlyList<ModelChoice> known)
    {
        spec = spec?.Trim() ?? "";
        if (agent != AgentNames.Cursor)
        {
            var at = spec.LastIndexOf('@');
            return at < 0 ? (spec, "") : (spec[..at], spec[(at + 1)..]);
        }

        var (model, effort) = SplitCursor(spec);
        return known.Any(m => m.Id == model && m.Efforts.Contains(effort)) ? (model, effort) : (spec, "");
    }

    /// <summary>For Claude Code: the model and effort to pass as separate flags (nulls when not given).</summary>
    public static (string? Model, string? Effort) ClaudeFlags(string? spec)
    {
        var (model, effort) = Decompose(AgentNames.ClaudeCode, spec, []);
        return (model.Length > 0 ? model : null, effort.Length > 0 ? effort : null);
    }

    private static (string Model, string Effort) SplitCursor(string id)
    {
        var match = CursorEffort().Match(id);
        return match.Success ? (match.Groups["model"].Value, match.Groups["effort"].Value) : (id, "");
    }

    // claude-opus-5-thinking-high-fast → claude-opus-5 + thinking-high-fast; claude-4.6-opus-max-thinking → claude-4.6-opus + max-thinking;
    // gpt-5.5-none → gpt-5.5 + none; composer-2.5-fast → composer-2.5 + fast
    [GeneratedRegex(@"^(?<model>.+?)-(?<effort>(?:thinking-)?(?:none|minimal|low|medium|high|xhigh|max|extra)(?:-thinking)?(?:-fast)?|thinking(?:-fast)?|fast)$")]
    private static partial Regex CursorEffort();
}
