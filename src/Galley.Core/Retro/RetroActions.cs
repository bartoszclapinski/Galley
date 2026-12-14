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
        return await TicketWriter.CreateAsync(directory, null, "R", id => new StringBuilder()
            .AppendLine("---")
            .AppendLine($"id: {id}")
            .AppendLine($"title: \"Instructions: {TicketWriter.OneLine(proposal.Title)}\"")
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
            .AppendLine($"- No other file changes besides `{ProjectInstructions.RelativePath}`")
            .ToString());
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
            ("setup", _) => (project with { Setup = change.Op == "remove" ? null : Text() }, $"setup = {(change.Op == "remove" ? "(none)" : value)}"),
            ("check", _) => (project with { Check = change.Op == "remove" ? null : Text() }, $"check = {(change.Op == "remove" ? "(none)" : value)}"),
            // What it was is written down with the change: that is what to set to take it back.
            ("model", "set") => (project with { Model = Text() }, $"model = {value} (was {project.Model ?? "the default"})"),
            ("agent", "set") => (project with { Agent = Text() }, $"agent = {value} (was {project.Agent ?? "the default"})"),
            ("review_model", "set") => (project with { ReviewModel = Text() }, $"review_model = {value}"),
            ("review_agent", "set") => (project with { ReviewAgent = Text() }, $"review_agent = {value}"),
            ("time_limit_minutes", "set") when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) && minutes > 0
                => (project with { TimeLimitMinutes = minutes }, $"time_limit_minutes = {minutes}"),
            ("budget_usd", "set") when Galley.Core.Runs.Usd.TryParse(value, out var usd)
                => (project with { BudgetUsd = usd }, $"budget_usd = {usd.ToString(CultureInfo.InvariantCulture)}"),
            _ => throw new InvalidOperationException($"Cannot apply '{change.Op} {change.Key} {value}'."),
        };
    }

    [GeneratedRegex(@"^R-(\d+)$")]
    private static partial Regex RetroTicketNumber();
}
