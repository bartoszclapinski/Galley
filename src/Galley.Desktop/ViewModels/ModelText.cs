using System.Text.RegularExpressions;
using Avalonia.Data.Converters;

namespace Galley.Desktop.ViewModels;

/// <summary>How a model is named for people in a model menu: "claude-opus-5-5" reads "Opus 5.5".</summary>
public static partial class ModelText
{
    public static readonly IValueConverter Name = new FuncValueConverter<string?, string>(NameOf);
    public static readonly IValueConverter About = new FuncValueConverter<string?, string>(AboutOf);
    public static readonly IValueConverter HasAbout = new FuncValueConverter<string?, bool>(id => AboutOf(id).Length > 0);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Learned = new(StringComparer.Ordinal);

    /// <summary>Names an agent gave its own models (Cursor's list says "Codex 5.3" for gpt-5.3-codex): used for ids nothing else names.</summary>
    public static void Learn(IEnumerable<Galley.Core.Agents.ModelChoice> models)
    {
        foreach (var model in models.Where(m => !string.IsNullOrWhiteSpace(m.Name)))
        {
            Learned[model.Id] = model.Name!;
        }
    }

    /// <summary>The name people know a model by; an id that is not recognised stays as it is.</summary>
    public static string NameOf(string? id)
    {
        id = id?.Trim() ?? "";
        if (id.Length == 0)
        {
            return "Default";
        }

        if (ClaudeId().Match(id) is { Success: true } m)
        {
            var family = char.ToUpperInvariant(m.Groups[1].Value[0]) + m.Groups[1].Value[1..];
            return m.Groups[2].Success ? $"{family} {m.Groups[2].Value}{(m.Groups[3].Success ? "." + m.Groups[3].Value : "")}" : family;
        }

        return Learned.GetValueOrDefault(id, id);
    }

    /// <summary>One line about what the model is good for, with its id; empty when nothing is known.</summary>
    public static string AboutOf(string? id)
    {
        id = id?.Trim() ?? "";
        var about = ClaudeId().Match(id) is { Success: true } m
            ? m.Groups[1].Value switch
            {
                "fable" => "For the toughest work",
                "opus" => "For complex work and everyday tasks",
                "sonnet" => "Efficient for simpler tasks",
                _ => "Fastest, for quick answers",
            }
            : "";
        return NameOf(id) == id ? about : about.Length == 0 ? id : $"{about} · {id}"; // the id, whenever the name is not the id itself
    }

    [GeneratedRegex(@"^(?:claude-)?(fable|opus|sonnet|haiku)(?:-(\d+)(?:-(\d+))?)?$")]
    private static partial Regex ClaudeId();
}
