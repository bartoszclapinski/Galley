using System.Text.Json;
using System.Text.Json.Serialization;

namespace Galley.Core.Projects;

/// <summary>The settings file exists but cannot be read right now (see <see cref="GalleyConfig.LoadAsync"/>).</summary>
public sealed class ConfigUnreadableException(string message, Exception inner) : IOException(message, inner);

/// <summary>A project Galley works on: a git repository with tickets in <c>.galley/tickets</c>.</summary>
public sealed record ProjectConfig
{
    public required string Path { get; init; }

    /// <summary>Keys of this project Galley does not know (a newer version's, or a typo): kept as they are when the file is saved.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? UnknownKeys { get; init; }

    /// <summary>Display name; defaults to the folder name.</summary>
    public string? Name { get; init; }

    /// <summary>The agent that does the work: "claude-code" (default) or "cursor".</summary>
    public string? Agent { get; init; }

    /// <summary>Defaults for runs started from the app.</summary>
    public string? Model { get; init; }

    public decimal? BudgetUsd { get; init; }

    /// <summary>Extra tools agents may use without asking, e.g. "Bash(dotnet test:*)".</summary>
    public IReadOnlyList<string> Allow { get; init; } = [];

    /// <summary>
    /// Command that checks a run's result, e.g. "dotnet test"; run in the worktree after the agent
    /// finishes. A failing check blocks Merge unless the owner overrides it.
    /// </summary>
    public string? Check { get; init; }

    /// <summary>
    /// Command that makes a new worktree buildable, e.g. "npm ci" or "dotnet restore"; run by Galley before the agent
    /// starts (not again in a later round, which works in the same worktree). It must leave only files git ignores.
    /// </summary>
    public string? Setup { get; init; }

    /// <summary>
    /// Files and directories (ending in "/") agents should not change in passing, e.g. "tests/conftest.py" or
    /// ".github/"; .galley/ always is. A change to them is pointed out to the reviewer and before a merge.
    /// </summary>
    public IReadOnlyList<string> Protected { get; init; } = [];

    /// <summary>The reviewer's model; null = automatic (a different model than the author's), "off" = no review.</summary>
    public string? ReviewModel { get; init; }

    /// <summary>The reviewer's agent: "claude-code" (default) or "cursor".</summary>
    public string? ReviewAgent { get; init; }

    /// <summary>The agent profile a ticket's first round gets when none is picked; null = none.</summary>
    public string? Profile { get; init; }

    /// <summary>Longest a run may work, in minutes; default 20 for agents that report no cost, else no limit.</summary>
    public int? TimeLimitMinutes { get; init; }

    /// <summary>How pull requests are merged: "merge" (default), "squash" or "rebase".</summary>
    public string MergeMethod { get; init; } = "merge";

    /// <summary>
    /// The branch new runs start from and their pull requests go into, as it is on origin (e.g. "develop");
    /// null = origin's default branch. A project without an origin starts runs from what is checked out.
    /// </summary>
    public string? BaseBranch { get; init; }

    /// <summary>
    /// How tickets' branches are named, e.g. "feat/{ticket}-{title}"; null = "galley/{ticket}-{title}".
    /// {ticket} is the ticket's id, {title} its title in a few words.
    /// </summary>
    public string? BranchPattern { get; init; }

    [JsonIgnore]
    public string DisplayName => Name ?? System.IO.Path.GetFileName(ProjectPaths.Normalize(Path));
}

/// <summary>
/// Which actions of the owner ask "are you sure?" first. Turning a confirmation off only skips the question.
/// </summary>
public sealed record ConfirmSettings
{
    public bool OpenPr { get; init; }
    public bool Merge { get; init; } = true;
    public bool SendBack { get; init; }
    public bool Drop { get; init; } = true;
}

/// <summary>
/// What the owner handed over to the Assistant. Nothing by default: every request of the Assistant waits for his
/// approval. A delegated kind of action is carried out as soon as the Assistant asks for it. Dropping,
/// permissions and limits are not here: they stay the owner's.
/// </summary>
public sealed record DelegateSettings
{
    /// <summary>Galley wakes the Assistant by itself when a run finished or failed and the ticket needs a decision. Each wake is a paid answer.</summary>
    public bool Wake { get; init; }

    public bool DraftTicket { get; init; }
    public bool StartRun { get; init; }
    public bool StopRun { get; init; }

    /// <summary>Only up to the round limit (see <see cref="Galley.Core.Assistant.Delegation.RoundCap"/>); past it a send back is the owner's again.</summary>
    public bool SendBack { get; init; }

    public bool OpenPr { get; init; }

    /// <summary>
    /// Merging a pull request, and only one <see cref="Galley.Core.Review.MergeGate"/> lets through: reviewed with no
    /// open finding, checks passed, no conflict, no protected file changed. Anything else stays the owner's click.
    /// </summary>
    public bool Merge { get; init; }

    /// <summary>
    /// With <see cref="Merge"/>: also work that no command and no check on GitHub looked at, when its review is clean
    /// (every intent line met, no open finding). For projects or tickets where there is nothing to run, such as
    /// documentation or a new project before its skeleton. Off: such a merge stays the owner's click.
    /// </summary>
    public bool MergeUnchecked { get; init; }

    /// <summary>
    /// The lab reviews itself (<see cref="Galley.Core.Retro.LabReview"/>): a retro starts when a plan is finished, and
    /// its proposals that cannot weaken a guard are applied without the owner. Each retro is a paid run.
    /// </summary>
    public bool Retro { get; init; }
}

/// <summary>
/// An agent profile: a named way of doing a ticket. Shared by all projects; only the owner adds, changes or deletes
/// one. A run started with it takes its agent, model and budget (unless it was given its own) and its instruction.
/// What agents may do (allowed commands, protected files) stays the project's: a profile gives no permissions.
/// </summary>
public sealed record AgentProfile
{
    /// <summary>Said for "no profile" on the command line, so no profile may be called that.</summary>
    public const string None = "none";

    public required string Name { get; init; }

    /// <summary>What tickets it is for, in a sentence: what the Assistant picks by.</summary>
    public string? UseFor { get; init; }

    public string Agent { get; init; } = "claude-code";

    /// <summary>The model, with its effort (e.g. "claude-opus-5-5@high"); null = the agent's default.</summary>
    public string? Model { get; init; }

    /// <summary>Added to the prompt of every run with this profile, after the project's own instructions.</summary>
    public string? Instruction { get; init; }

    /// <summary>What a run may spend, in USD; null = as without a profile.</summary>
    public decimal? BudgetUsd { get; init; }

    /// <summary>The skills its runs get, by name (see <see cref="Galley.Core.Skills.SkillLibrary"/>).</summary>
    public IReadOnlyList<string> Skills { get; init; } = [];

    /// <summary>The reviewer's agent for its runs; null = as the project has it.</summary>
    public string? ReviewAgent { get; init; }

    /// <summary>The reviewer's model for its runs ("off" = no review); null = as the project has it.</summary>
    public string? ReviewModel { get; init; }

    // By content, the list too: the config is read again and again, and an unchanged profile is the same profile.
    public bool Equals(AgentProfile? other) => other is not null
        && (Name, UseFor, Agent, Model, Instruction, BudgetUsd, ReviewAgent, ReviewModel) == (other.Name, other.UseFor, other.Agent, other.Model, other.Instruction, other.BudgetUsd, other.ReviewAgent, other.ReviewModel)
        && Skills.SequenceEqual(other.Skills);

    public override int GetHashCode() => HashCode.Combine(Name, UseFor, Agent, Model, Instruction, BudgetUsd, Skills.Count, ReviewModel);

    /// <summary>The model to use on <paramref name="agent"/>: another agent's model means nothing to it.</summary>
    public string? ModelFor(string agent) => agent == Agent ? Model : null;
}

/// <summary>Galley's own settings, kept in <c>~/.galley/projects.json</c>.</summary>
public sealed record GalleyConfig
{
    /// <summary>
    /// Keys Galley does not know: written by a newer version, or mistyped (daily_budget for daily_budget_usd).
    /// They are kept when the file is saved instead of being erased, and <see cref="UnknownKeyNote"/> names them.
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? UnknownKeys { get; init; }

    /// <summary>Said once where the owner sees it: a mistyped key means a setting he believes is set and is not.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? UnknownKeyNote
    {
        get
        {
            var names = (UnknownKeys?.Keys ?? Enumerable.Empty<string>())
                .Concat(Projects.SelectMany(p => (p.UnknownKeys?.Keys ?? Enumerable.Empty<string>()).Select(k => $"{k} (project {System.IO.Path.GetFileName(p.Path)})")))
                .ToList();
            return names.Count == 0 ? null : $"projects.json has keys Galley does not know and ignores: {string.Join(", ", names)}. Check their spelling.";
        }
    }

    /// <summary>The owner's limit for a day, in USD; 0 (the default) = no daily limit.</summary>
    public decimal DailyBudgetUsd { get; init; }

    /// <summary>What one run may spend when neither the start nor the project gives an amount, in USD; 0 (the default) = what is left of the day.</summary>
    public decimal RunBudgetUsd { get; init; }

    /// <summary>What one answer of the Assistant may spend, in USD; 0 (the default) = no limit per answer.</summary>
    public decimal AssistantBudgetUsd { get; init; }

    /// <summary>How long an agent may work on one run, in minutes, when the project does not say; 0 (the default) = 20 for agents that report no cost, else no limit.</summary>
    public int TimeLimitMinutes { get; init; }

    /// <summary>
    /// How many rounds a ticket usually gets; 0 (the default) = no limit. Past it nothing is sent back without the
    /// owner being asked first: a ticket that keeps going round is a sign to merge, drop or rethink it.
    /// </summary>
    public int RoundLimit { get; init; }

    /// <summary>The Cursor CLI: "agent" on PATH (default), its launcher or its install directory.</summary>
    public string? CursorCli { get; init; }

    /// <summary>The owner's editor, for opening a project or a worktree: a command on PATH ("code", "cursor") or a full path; null = VS Code or Cursor, whichever is found.</summary>
    public string? Editor { get; init; }
    public ConfirmSettings Confirm { get; init; } = new();
    public DelegateSettings Delegate { get; init; } = new();

    /// <summary>Width of the Assistant panel in the app, as the owner last dragged it; null = the default.</summary>
    public int? AssistantWidth { get; init; }

    /// <summary>The app's zoom (Ctrl and + or -), as the owner last set it; null = 100%.</summary>
    public double? Zoom { get; init; }

    /// <summary>Widths of the Runs table's columns in the app, by name, as the owner set them (0 = hidden); null = the defaults.</summary>
    public IReadOnlyDictionary<string, int>? RunsColumns { get; init; }

    /// <summary>
    /// Models to offer besides the ones Galley knows, per agent: e.g. "models": { "claude-code": ["claude-opus-6"] }.
    /// For a model that came out after this version of Galley.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Models { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyList<ProjectConfig> Projects { get; init; } = [];

    /// <summary>The owner's agent profiles.</summary>
    public IReadOnlyList<AgentProfile> Profiles { get; init; } = [];

    public AgentProfile? FindProfile(string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : Profiles.FirstOrDefault(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        // The file is edited by hand too: a comment or a comma after the last entry is not a reason to fail.
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Reads the config; a missing file means defaults.</summary>
    /// <exception cref="ConfigUnreadableException">
    /// The file is there but cannot be read right now: it is being written, or was edited into something that is
    /// not valid JSON. It is an <see cref="IOException"/>, so whoever tolerates a file that cannot be read
    /// tolerates this too.
    /// </exception>
    public static async Task<GalleyConfig> LoadAsync(string path, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(path))
        {
            return new GalleyConfig();
        }

        try
        {
            await using var stream = File.OpenRead(path);
            return await JsonSerializer.DeserializeAsync<GalleyConfig>(stream, Json, cancellationToken) ?? new GalleyConfig();
        }
        catch (JsonException e)
        {
            throw new ConfigUnreadableException($"{path} is not valid JSON ({e.Message}). Fix or restore the file.", e);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new ConfigUnreadableException($"{path} cannot be read right now ({e.Message}).", e);
        }
    }

    /// <summary>Writes the config atomically (a temp file of its own, then replace), so two writers never share a half-written file.</summary>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(this, Json), cancellationToken);
            File.Move(temp, path, overwrite: true);
        }
        catch (UnauthorizedAccessException e)
        {
            throw new IOException($"{path} cannot be written right now ({e.Message}).", e); // open elsewhere: the same as any other failed write
        }
        finally
        {
            if (File.Exists(temp))
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // a leftover temp file is harmless
                }
            }
        }
    }

    /// <summary>Adds a project unless one with the same path is already there.</summary>
    public GalleyConfig WithProject(ProjectConfig project) =>
        Projects.Any(p => ProjectPaths.Same(p.Path, project.Path))
            ? this
            : this with { Projects = [.. Projects, project] };
}

public static class ProjectPaths
{
    /// <summary>Full path with native separators and no trailing separator, for comparing paths.</summary>
    public static string Normalize(string path) =>
        System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));

    public static bool Same(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
