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
        var undo = proposal is { Layer: ProposalLayer.Settings, Setting: { Key: "model" or "agent", Op: "set" } setting } ? await UndoOfAsync(retro.ProjectPath, setting) : null;
        var outcome = proposal.Layer switch
        {
            ProposalLayer.Instructions => $"Created ticket {ticketId}",
            ProposalLayer.Settings => await ApplySettingAsync(retro.ProjectPath, proposal.Setting!),
            _ => "Noted.",
        };
        await eventLog.AppendAsync(new RetroDecided
        {
            RunId = retro.RetroId, ProposalId = proposal.Id, Accepted = true, DecidedBy = decidedBy, Outcome = outcome, TicketId = ticketId, Undo = undo,
        });
        return outcome;
    }

    /// <summary>The change that takes <paramref name="change"/> back: the setting's value as it stands now, before the change.</summary>
    private async Task<SettingChange?> UndoOfAsync(string projectPath, SettingChange change)
    {
        var project = (await GalleyConfig.LoadAsync(configPath)).Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, projectPath));
        return project is null ? null : new SettingChange { Key = change.Key, Op = "set", Value = (change.Key == "model" ? project.Model : project.Agent) ?? "" };
    }

    /// <summary>
    /// Takes an accepted change of the agent or model back, in one move. Refused when the setting was changed again
    /// since: the value to go back to would overwrite a later decision.
    /// </summary>
    public async Task<string> UndoAsync(RetroSummary retro, RetroProposal proposal, string undoneBy = "desktop")
    {
        if (!retro.Decisions.TryGetValue(proposal.Id, out var decision) || decision.Undo is not { } undo || proposal.Setting is not { } applied || retro.Undone.Contains(proposal.Id))
        {
            throw new InvalidOperationException("There is nothing to take back here.");
        }

        var project = (await GalleyConfig.LoadAsync(configPath)).Projects.FirstOrDefault(p => ProjectPaths.Same(p.Path, retro.ProjectPath))
            ?? throw new InvalidOperationException("The project is not in projects.json any more.");
        var now = (undo.Key == "model" ? project.Model : project.Agent) ?? "";
        if (now != applied.Value.Trim())
        {
            throw new InvalidOperationException($"{undo.Key} was changed again since (it is {(now.Length == 0 ? "the default" : now)} now), so it is left as it is.");
        }

        var outcome = await ApplySettingAsync(retro.ProjectPath, undo);
        await eventLog.AppendAsync(new RetroUndone { RunId = retro.RetroId, ProposalId = proposal.Id, UndoneBy = undoneBy, Outcome = outcome });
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
