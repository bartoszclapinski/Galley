using System.Text.RegularExpressions;

namespace Galley.Core.Git;

/// <summary>Where a folder stands with git, as far as Galley needs it to run agents there.</summary>
public enum FolderGit
{
    /// <summary>Not in any git repository.</summary>
    NotRepository,

    /// <summary>A repository without a commit yet: no run can fork a worktree off it.</summary>
    NoCommit,

    /// <summary>A repository with at least one commit: ready for runs.</summary>
    Ready,
}

/// <summary>What a folder offered as a project looks like, read without changing anything.</summary>
public sealed record FolderInspection
{
    public required string Folder { get; init; }
    public required FolderGit Git { get; init; }

    /// <summary>The repository's root (null when not a repository). The project is registered by it.</summary>
    public string? RepositoryRoot { get; init; }

    /// <summary>The folder lies inside a repository whose root is a folder above it: adding it adds that repository.</summary>
    public bool InsideOtherRepository { get; init; }

    /// <summary>origin's URL, if there is an origin.</summary>
    public string? Origin { get; init; }

    /// <summary>"owner/name" when origin is on GitHub; null otherwise.</summary>
    public string? GitHubRepository { get; init; }

    /// <summary>The files a first commit would hold (.gitignore respected); only for <see cref="FolderGit.NoCommit"/>.</summary>
    public IReadOnlyList<string> FilesToCommit { get; init; } = [];

    /// <summary>The owner's git identity ("Name &lt;email&gt;"), or null when git has none for this folder.</summary>
    public string? Identity { get; init; }
}

/// <summary>
/// Turns a folder into something Galley can run agents in: a git repository with a first commit. Every step is
/// local and taken only on the owner's click; nothing here talks to GitHub.
/// </summary>
public static partial class ProjectFolder
{
    /// <summary>The branch a repository created by Galley starts on.</summary>
    public const string FirstBranch = "main";

    public static async Task<FolderInspection> InspectAsync(string folder)
    {
        folder = Path.GetFullPath(folder);
        if (!Directory.Exists(folder))
        {
            throw new GitException($"The folder does not exist: {folder}");
        }

        var identity = await IdentityAsync(folder);
        var (inRepo, top, _) = await GitCli.TryRunAsync(folder, "rev-parse", "--show-toplevel");
        if (inRepo != 0)
        {
            return new FolderInspection { Folder = folder, Git = FolderGit.NotRepository, Identity = identity };
        }

        var root = Path.GetFullPath(top.Trim());
        var hasCommit = (await GitCli.TryRunAsync(folder, "rev-parse", "--verify", "--quiet", "HEAD^{commit}")).ExitCode == 0;
        var (hasOrigin, origin, _) = await GitCli.TryRunAsync(folder, "remote", "get-url", "origin");
        var files = hasCommit ? [] : await UntrackedAsync(root);
        return new FolderInspection
        {
            Folder = folder,
            Git = hasCommit ? FolderGit.Ready : FolderGit.NoCommit,
            RepositoryRoot = root,
            InsideOtherRepository = !SamePath(root, folder),
            Origin = hasOrigin == 0 ? origin.Trim() : null,
            GitHubRepository = hasOrigin == 0 ? GitHubName(origin.Trim()) : null,
            FilesToCommit = files,
            Identity = identity,
        };
    }

    /// <summary>Makes the folder a git repository on <see cref="FirstBranch"/>. Nothing is committed yet.</summary>
    public static async Task InitAsync(string folder)
    {
        var inspection = await InspectAsync(folder);
        if (inspection.Git != FolderGit.NotRepository)
        {
            throw new GitException($"{inspection.Folder} is already in a git repository ({inspection.RepositoryRoot}).");
        }

        await GitCli.RunAsync(inspection.Folder, "init", "--quiet", "-b", FirstBranch);
    }

    /// <summary>
    /// The first commit of a repository that has none: what is in the folder (.gitignore respected), or a README
    /// with the project's name when there is nothing. Made as the owner; without a git identity it is refused,
    /// since a commit signed by someone else would go to GitHub under that name. Returns the commit.
    /// </summary>
    public static async Task<string> FirstCommitAsync(string repositoryRoot, string projectName)
    {
        var inspection = await InspectAsync(repositoryRoot);
        if (inspection.Git != FolderGit.NoCommit)
        {
            throw new GitException(inspection.Git == FolderGit.Ready
                ? $"{inspection.RepositoryRoot} has commits already."
                : $"{inspection.Folder} is not a git repository.");
        }

        if (inspection.Identity is null)
        {
            throw new GitException(NoIdentity);
        }

        var root = inspection.RepositoryRoot!;
        if (inspection.FilesToCommit.Count == 0)
        {
            await File.WriteAllTextAsync(Path.Combine(root, "README.md"), $"# {projectName}\n");
        }

        await GitCli.RunAsync(root, "add", "--all");
        await GitCli.RunAsync(root, "commit", "--quiet", "-m", "Initial commit");
        return await GitCli.RunAsync(root, "rev-parse", "HEAD");
    }

    public const string NoIdentity =
        "git does not know who you are, and the first commit would carry your name. Set it once in a terminal: "
        + "git config --global user.name \"Your Name\" and git config --global user.email you@example.com";

    /// <summary>"owner/name" of a GitHub URL in any of git's forms; null for anything not on github.com.</summary>
    public static string? GitHubName(string url)
    {
        var match = GitHubUrl().Match(url.Trim());
        return match.Success ? $"{match.Groups["owner"].Value}/{match.Groups["name"].Value}" : null;
    }

    [GeneratedRegex(@"^(?:https?://(?:[^@/]+@)?github\.com/|git@github\.com:|ssh://git@github\.com/)(?<owner>[A-Za-z0-9-]+)/(?<name>[A-Za-z0-9._-]+?)(?:\.git)?/?$", RegexOptions.IgnoreCase)]
    private static partial Regex GitHubUrl();

    private static async Task<string?> IdentityAsync(string folder)
    {
        var (_, name, _) = await GitCli.TryRunAsync(folder, "config", "user.name");
        var (_, email, _) = await GitCli.TryRunAsync(folder, "config", "user.email");
        return string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email) ? null : $"{name.Trim()} <{email.Trim()}>";
    }

    private static async Task<IReadOnlyList<string>> UntrackedAsync(string root)
    {
        // Staged files count too: someone may have run "git add" before Galley saw the folder.
        var (_, others, _) = await GitCli.TryRunAsync(root, "ls-files", "--others", "--exclude-standard");
        var (_, staged, _) = await GitCli.TryRunAsync(root, "ls-files", "--cached");
        return [.. others.Split('\n').Concat(staged.Split('\n')).Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().Order(StringComparer.OrdinalIgnoreCase)];
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
