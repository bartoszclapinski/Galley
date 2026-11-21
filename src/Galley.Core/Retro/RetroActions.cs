using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Galley.Core.Events;
using Galley.Core.Projects;
using Galley.Core.Tickets;

namespace Galley.Core.Retro;

/// <summary>
/// The owner's decisions about retro proposals. Accepting never changes code or instructions directly:
/// an instructions change becomes a ticket (run, review, pull request, merge by the owner); a settings
/// change is written to projects.json; process advice is only recorded.
/// </summary>
public sealed partial class RetroActions(IEventLog eventLog, string configPath)
{
    public async Task<string> AcceptAsync(RetroSummary retro, RetroProposal proposal, string decidedBy = "desktop")
    {
        var ticketId = proposal.Layer == ProposalLayer.Instructions ? await CreateTicketAsync(retro, proposal) : null;
        var outcome = proposal.Layer switch
        {
            ProposalLayer.Instructions => $"Created ticket {ticketId}",
            ProposalLayer.Settings => await ApplySettingAsync(retro.ProjectPath, proposal.Setting!),
            _ => "Noted.",
        };
        await eventLog.AppendAsync(new RetroDecided
        {
            RunId = retro.RetroId, ProposalId = proposal.Id, Accepted = true, DecidedBy = decidedBy, Outcome = outcome, TicketId = ticketId,
        });
        return outcome;
    }

    public Task RejectAsync(RetroSummary retro, RetroProposal proposal, string? note, string decidedBy = "desktop") =>
        eventLog.AppendAsync(new RetroDecided
        {
            RunId = retro.RetroId, ProposalId = proposal.Id, Accepted = false, DecidedBy = decidedBy, Note = note,
        });

    /// <summary>Writes the ticket R-nnn into the project's backlog; it runs like any other ticket.</summary>
    public static async Task<string> CreateTicketAsync(RetroSummary retro, RetroProposal proposal)
    {
        var directory = Path.Combine(retro.ProjectPath, ".galley", "tickets");
        Directory.CreateDirectory(directory);
        var next = Directory.EnumerateFiles(directory, "R-*.md")
            .Select(f => RetroTicketNumber().Match(Path.GetFileNameWithoutExtension(f)))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0).Max() + 1;
        var id = $"R-{next:000}";

        var body = new StringBuilder()
            .AppendLine("---")
            .AppendLine($"id: {id}")
            .AppendLine($"title: \"Instructions: {proposal.Title.Replace("\"", "'")}\"")
            .AppendLine("---")
            .AppendLine()
            .AppendLine($"Update the project's agent instructions in `{ProjectInstructions.RelativePath}` (create the file if it does not exist).")
            .AppendLine($"Proposed by the retro {retro.RetroId} ({proposal.Id}); evidence: {string.Join(", ", proposal.Evidence)}.")
            .AppendLine()
            .AppendLine("The change:")
            .AppendLine()
            .AppendLine("```text")
            .AppendLine(proposal.Change.Trim())
            .AppendLine("```")
            .AppendLine()
            .AppendLine($"Expected effect: {proposal.ExpectedEffect}")
            .AppendLine()
            .AppendLine("## Intent")
            .AppendLine($"- `{ProjectInstructions.RelativePath}` contains the change above, worded as short, concrete rules")
            .AppendLine("- Existing instructions are kept unless the change says to replace them, and nothing is duplicated")
            .AppendLine($"- No other file changes besides `{ProjectInstructions.RelativePath}`");

        await File.WriteAllTextAsync(Path.Combine(directory, id + ".md"), body.ToString());
        return id;
    }

    /// <summary>Applies one setting to the project in projects.json and says what changed.</summary>
    public async Task<string> ApplySettingAsync(string projectPath, SettingChange change)
    {
        var config = await GalleyConfig.LoadAsync(configPath);
        var project = config.Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath))
            ?? throw new InvalidOperationException("The project is not in projects.json; add it first.");
        var (updated, description) = Apply(project, change);
        await (config with { Projects = config.Projects.Select(p => p == project ? updated : p).ToList() }).SaveAsync(configPath);
        return description;
    }

    public static (ProjectConfig Project, string Description) Apply(ProjectConfig project, SettingChange change)
    {
        var value = change.Value.Trim();
        string? Text() => value.Length == 0 ? null : value;

        return (change.Key, change.Op) switch
        {
            ("allow", "add") => (project with { Allow = project.Allow.Contains(value) ? project.Allow : [.. project.Allow, value] }, $"allow += {value}"),
            ("allow", "remove") => (project with { Allow = project.Allow.Where(a => a != value).ToList() }, $"allow -= {value}"),
            ("allow", "set") => (project with { Allow = [value] }, $"allow = [{value}]"),
            ("check", _) => (project with { Check = change.Op == "remove" ? null : Text() }, $"check = {(change.Op == "remove" ? "(none)" : value)}"),
            ("model", "set") => (project with { Model = Text() }, $"model = {value}"),
            ("agent", "set") => (project with { Agent = Text() }, $"agent = {value}"),
            ("review_model", "set") => (project with { ReviewModel = Text() }, $"review_model = {value}"),
            ("review_agent", "set") => (project with { ReviewAgent = Text() }, $"review_agent = {value}"),
            ("time_limit_minutes", "set") when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
                => (project with { TimeLimitMinutes = minutes }, $"time_limit_minutes = {minutes}"),
            ("budget_usd", "set") when decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var usd) && usd > 0
                => (project with { BudgetUsd = usd }, $"budget_usd = {usd.ToString(CultureInfo.InvariantCulture)}"),
            _ => throw new InvalidOperationException($"Cannot apply '{change.Op} {change.Key} {value}'."),
        };
    }

    [GeneratedRegex(@"^R-(\d+)$")]
    private static partial Regex RetroTicketNumber();
}
