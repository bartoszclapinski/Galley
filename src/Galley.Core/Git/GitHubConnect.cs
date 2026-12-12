using System.Text.RegularExpressions;

namespace Galley.Core.Git;

/// <summary>What the GitHub CLI says about the owner: whether Galley can create or reach repositories as them.</summary>
/// <param name="Account">The login gh works as; null when gh is missing or not logged in.</param>
/// <param name="Organizations">Organisations the account belongs to (where a repository may also be created).</param>
/// <param name="Problem">Why nothing can be done on GitHub now, in words for the owner; null when all is well.</param>
public sealed record GitHubAccount(string? Account, IReadOnlyList<string> Organizations, string? Problem);

/// <summary>
/// Connects a project's repository to GitHub: a new repository created through the owner's own gh login, or one
/// that exists. Both leave the machine, so the app calls them only after the owner's confirmation naming exactly
/// what happens. Galley never sees a token: gh holds the login, and when there is none the owner logs in on their own.
/// </summary>
public sealed partial class GitHubConnect(Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>>? gh = null)
{
    private readonly Func<string, IReadOnlyList<string>, Task<(int ExitCode, string Stdout, string Stderr)>> _gh =
        gh ?? ((cwd, args) => ProcessRunner.RunAsync("gh", cwd, args));

    public const string NotInstalled = "The GitHub CLI (gh) is not installed. Install it (winget install GitHub.cli), then run gh auth login in a terminal.";
    public const string NotLoggedIn = "The GitHub CLI (gh) is not logged in. Run gh auth login in a terminal, then try again.";

    public async Task<GitHubAccount> AccountAsync(string cwd)
    {
        (int ExitCode, string Stdout, string Stderr) user;
        try
        {
            user = await _gh(cwd, ["api", "user", "--jq", ".login"]);
        }
        catch (GitException)
        {
            return new GitHubAccount(null, [], NotInstalled); // could not be started
        }

        if (user.ExitCode != 0 || string.IsNullOrWhiteSpace(user.Stdout))
        {
            return new GitHubAccount(null, [], NotLoggedIn);
        }

        var orgs = await _gh(cwd, ["api", "user/orgs", "--jq", ".[].login"]);
        var names = orgs.ExitCode == 0 ? orgs.Stdout.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList() : [];
        return new GitHubAccount(user.Stdout.Trim(), names, null);
    }

    /// <summary>Why a repository cannot be called that on GitHub; null when the name is fine.</summary>
    public static string? NameProblem(string name) =>
        string.IsNullOrWhiteSpace(name) ? "Give the repository a name."
        : !RepositoryName().IsMatch(name) ? "A repository name may hold letters, digits, '-', '_' and '.' only."
        : name is "." or ".." ? "That name is not allowed on GitHub."
        : null;

    /// <summary>
    /// Creates <paramref name="owner"/>/<paramref name="name"/> on GitHub, sets it as origin and pushes the
    /// current branch. The repository must have a commit and no origin. Returns "owner/name".
    /// </summary>
    public async Task<string> CreateAsync(string repositoryRoot, string owner, string name, bool isPrivate)
    {
        if (NameProblem(name) is { } problem)
        {
            throw new GitException(problem);
        }

        await RequireReadyWithoutOriginAsync(repositoryRoot);
        var full = $"{owner}/{name}";
        var (exitCode, _, stderr) = await _gh(repositoryRoot,
            ["repo", "create", full, isPrivate ? "--private" : "--public", "--source", repositoryRoot, "--remote", "origin", "--push"]);
        if (exitCode != 0)
        {
            throw new GitException(stderr.Contains("already exists", StringComparison.OrdinalIgnoreCase)
                ? $"{full} already exists on GitHub. Pick another name, or connect to it as an existing repository."
                : $"GitHub did not create {full}: {stderr.Trim()}");
        }

        return full;
    }

    /// <summary>Sets an existing GitHub repository as origin (see <see cref="AttachOriginAsync"/>). Returns "owner/name".</summary>
    public static async Task<string> ConnectAsync(string repositoryRoot, string url)
    {
        var name = ProjectFolder.GitHubName(url)
            ?? throw new GitException("That is not the address of a GitHub repository (e.g. https://github.com/you/project).");
        await AttachOriginAsync(repositoryRoot, url.Trim());
        return name;
    }

    /// <summary>
    /// Sets <paramref name="url"/> as origin. An empty remote gets the current branch pushed. A remote with commits
    /// is accepted when the two histories are one line (the remote is ahead, behind or the same); the local
    /// commits it lacks are pushed. Unrelated or diverged histories are refused and origin is taken off again:
    /// Galley does not force a push nor join two histories.
    /// </summary>
    public static async Task AttachOriginAsync(string repositoryRoot, string url)
    {
        await RequireReadyWithoutOriginAsync(repositoryRoot);
        var branch = await GitCli.RunAsync(repositoryRoot, "branch", "--show-current");
        await GitCli.RunAsync(repositoryRoot, "remote", "add", "origin", url);
        try
        {
            var (reached, heads, error) = await GitCli.TryRunAsync(repositoryRoot, "ls-remote", "--heads", "origin");
            if (reached != 0)
            {
                throw new GitException($"Could not reach {url}: {error.Trim()}");
            }

            if (heads.Trim().Length == 0)
            {
                await GitCli.RunAsync(repositoryRoot, "push", "--quiet", "--set-upstream", "origin", branch);
                return;
            }

            var remoteBranch = await RemoteDefaultAsync(repositoryRoot) ?? branch;
            await GitCli.RunAsync(repositoryRoot, "fetch", "--quiet", "origin");
            var remoteRef = $"origin/{remoteBranch}";
            if ((await GitCli.TryRunAsync(repositoryRoot, "rev-parse", "--verify", "--quiet", remoteRef)).ExitCode != 0)
            {
                throw new GitException($"{url} has commits, but no branch '{remoteBranch}'. Connect it by hand, or pick an empty repository.");
            }

            if (await IsAncestorAsync(repositoryRoot, "HEAD", remoteRef))
            {
                return; // the same, or the remote is ahead: nothing of ours is missing there
            }

            if (await IsAncestorAsync(repositoryRoot, remoteRef, "HEAD"))
            {
                await GitCli.RunAsync(repositoryRoot, "push", "--quiet", "--set-upstream", "origin", $"{branch}:{remoteBranch}");
                return;
            }

            throw new GitException($"{url} already has commits that are not part of this folder's history. "
                + "Galley does not overwrite them nor join the two; pick an empty repository, or clone that one instead.");
        }
        catch
        {
            await GitCli.TryRunAsync(repositoryRoot, "remote", "remove", "origin"); // as it was before
            throw;
        }
    }

    private static async Task RequireReadyWithoutOriginAsync(string repositoryRoot)
    {
        var inspection = await ProjectFolder.InspectAsync(repositoryRoot);
        if (inspection.Git != FolderGit.Ready)
        {
            throw new GitException("The repository needs its first commit before it can go to GitHub.");
        }

        if (inspection.Origin is { } origin)
        {
            throw new GitException($"This repository is connected already (origin: {origin}).");
        }
    }

    private static async Task<bool> IsAncestorAsync(string root, string ancestor, string of) =>
        (await GitCli.TryRunAsync(root, "merge-base", "--is-ancestor", ancestor, of)).ExitCode == 0;

    private static async Task<string?> RemoteDefaultAsync(string root)
    {
        const string Prefix = "ref: refs/heads/";
        var (exitCode, output, _) = await GitCli.TryRunAsync(root, "ls-remote", "--symref", "origin", "HEAD");
        var line = exitCode == 0 ? output.Split('\n').FirstOrDefault(l => l.StartsWith(Prefix, StringComparison.Ordinal)) : null;
        return line?[Prefix.Length..].Split('\t', ' ')[0].Trim();
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepositoryName();
}
