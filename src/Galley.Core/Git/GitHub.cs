using System.Text.Json;

namespace Galley.Core.Git;

public sealed record GitHubRepository(string NameWithOwner, string DefaultBranch);

public sealed record PullRequestRef(int Number, string Url);

/// <summary>State as GitHub reports it: OPEN, MERGED or CLOSED; mergeable: MERGEABLE, CONFLICTING or UNKNOWN.</summary>
/// <param name="ChecksRunning">GitHub is still running checks on the pull request (e.g. its tests in Actions).</param>
public sealed record PullRequestStatus(string State, string Mergeable, bool ChecksRunning = false)
{
    /// <summary>From <c>gh pr view --json state,mergeable,statusCheckRollup</c>.</summary>
    public static PullRequestStatus FromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        // A check run has a status (QUEUED, IN_PROGRESS, COMPLETED…); a commit status has a state (PENDING, SUCCESS…).
        var running = root.TryGetProperty("statusCheckRollup", out var checks) && checks.ValueKind == JsonValueKind.Array
            && checks.EnumerateArray().Any(c =>
                c.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String ? status.GetString() != "COMPLETED"
                : c.TryGetProperty("state", out var state) && state.GetString() is "PENDING" or "EXPECTED");
        var list = new List<string>();
        var failed = false;
        if (checks.ValueKind == JsonValueKind.Array)
        {
            foreach (var check in checks.EnumerateArray())
            {
                string? Text(string name) => check.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;
                var result = Text("status") is { } status ? (status == "COMPLETED" ? Text("conclusion") ?? status : status) : Text("state") ?? "UNKNOWN";
                list.Add($"{Text("name") ?? Text("context") ?? "check"}: {result.ToLowerInvariant().Replace('_', ' ')}");
                // Finished, and not well: anything but a success (or a check that was skipped on purpose).
                failed |= result is not ("SUCCESS" or "NEUTRAL" or "SKIPPED" or "QUEUED" or "IN_PROGRESS" or "WAITING" or "REQUESTED" or "PENDING" or "EXPECTED");
            }
        }

        return new PullRequestStatus(
            root.GetProperty("state").GetString() ?? "UNKNOWN",
            root.GetProperty("mergeable").GetString() ?? "UNKNOWN",
            running)
        {
            MergeState = root.TryGetProperty("mergeStateStatus", out var merge) && merge.ValueKind == JsonValueKind.String ? merge.GetString() ?? "UNKNOWN" : "UNKNOWN",
            Checks = list,
            ChecksFailed = failed,
        };
    }

    /// <summary>A check of the pull request finished and did not pass.</summary>
    public bool ChecksFailed { get; init; }

    /// <summary>GitHub's own word on whether it would merge now: CLEAN, BLOCKED (a rule of the repository is not met), BEHIND, DIRTY, UNSTABLE, UNKNOWN.</summary>
    public string MergeState { get; init; } = "UNKNOWN";

    /// <summary>The pull request's checks, one line each ("test: success").</summary>
    public IReadOnlyList<string> Checks { get; init; } = [];

    /// <summary>The state in words, for the Assistant: what GitHub would say to a merge now, and why.</summary>
    public string Describe(int number)
    {
        if (!IsOpen)
        {
            return $"Pull request #{number} on GitHub: {State.ToLowerInvariant()}.";
        }

        var merge = HasConflicts ? "it conflicts with the base branch, so it cannot be merged until the branch is updated"
            : ChecksRunning ? "its checks are still running; a repository that requires them refuses a merge until they pass"
            : MergeState switch
            {
                "CLEAN" or "HAS_HOOKS" => "GitHub would merge it now",
                "BLOCKED" => "GitHub refuses a merge now: a rule of the repository is not met (a required check failed or is missing, or a review is required)",
                "BEHIND" => "its branch is behind the base branch and the repository requires it to be up to date",
                "UNSTABLE" => "it can be merged, but a check that is not required failed",
                "DRAFT" => "it is a draft",
                _ => "GitHub has not worked out yet whether it can be merged",
            };
        return $"Pull request #{number} on GitHub: open; {merge}."
            + (Checks.Count > 0 ? " Checks: " + string.Join(", ", Checks) + "." : " It has no checks.");
    }

    public bool IsOpen => State == "OPEN";
    public bool IsMerged => State == "MERGED";
    public bool IsClosed => State == "CLOSED";
    public bool HasConflicts => Mergeable == "CONFLICTING";
}

/// <summary>Pull requests on the project's GitHub repository.</summary>
public interface IPullRequests
{
    /// <summary>The GitHub repository behind a local repository, or null when it has no GitHub remote.</summary>
    Task<GitHubRepository?> RepositoryAsync(string repositoryRoot);

    /// <summary>Pushes a local branch to origin (creating or updating it) and returns the pushed commit.</summary>
    Task<string> PushAsync(string repositoryRoot, string branch);

    Task<PullRequestRef> OpenAsync(string repositoryRoot, string branch, string baseBranch, string title, string body);

    /// <summary>Whether origin still has the branch. A branch whose pull request was merged is usually deleted there.</summary>
    Task<bool> BranchExistsAsync(string repositoryRoot, string branch) => Task.FromResult(true);

    Task<PullRequestStatus> StatusAsync(string repositoryRoot, int number);

    /// <summary>Merges the PR with "merge", "squash" or "rebase". Never deletes the branch. Returns the merge commit.</summary>
    /// <param name="headCommit">The commit that was checked and reviewed; GitHub refuses when the pull request has moved on since.</param>
    Task<string?> MergeAsync(string repositoryRoot, int number, string method, string? headCommit = null);

    Task CloseAsync(string repositoryRoot, int number, string comment);
}

/// <summary>Pull requests through the GitHub CLI (<c>gh</c>), using the owner's own login.</summary>
public sealed class GitHubPullRequests : IPullRequests
{
    public async Task<GitHubRepository?> RepositoryAsync(string repositoryRoot)
    {
        var (exitCode, stdout, _) = await Gh(repositoryRoot, ["repo", "view", "--json", "nameWithOwner,defaultBranchRef"]);
        if (exitCode != 0)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(stdout);
        return new GitHubRepository(
            doc.RootElement.GetProperty("nameWithOwner").GetString()!,
            doc.RootElement.GetProperty("defaultBranchRef").GetProperty("name").GetString()!);
    }

    public async Task<string> PushAsync(string repositoryRoot, string branch)
    {
        await GitCli.RunAsync(repositoryRoot, "push", "--quiet", "--set-upstream", "origin", branch);
        return await GitCli.RunAsync(repositoryRoot, "rev-parse", branch);
    }

    public async Task<PullRequestRef> OpenAsync(string repositoryRoot, string branch, string baseBranch, string title, string body)
    {
        var url = await GhOrThrow(repositoryRoot, ["pr", "create", "--head", branch, "--base", baseBranch, "--title", title, "--body-file", "-"], body);
        url = url.Split('\n', StringSplitOptions.RemoveEmptyEntries).Last().Trim();
        return int.TryParse(url[(url.LastIndexOf('/') + 1)..], out var number)
            ? new PullRequestRef(number, url)
            : throw new GitException($"Unexpected output from gh pr create: {url}");
    }

    public async Task<bool> BranchExistsAsync(string repositoryRoot, string branch)
    {
        // Exit code 2 = origin answered and has no such branch; anything else (offline) is not a "no".
        var (exitCode, _, _) = await GitCli.TryRunAsync(repositoryRoot, "ls-remote", "--exit-code", "--heads", "origin", "refs/heads/" + branch);
        return exitCode != 2;
    }

    public async Task<PullRequestStatus> StatusAsync(string repositoryRoot, int number)
    {
        return PullRequestStatus.FromJson(await GhOrThrow(repositoryRoot, ["pr", "view", number.ToString(), "--json", "state,mergeable,mergeStateStatus,statusCheckRollup"]));
    }

    public async Task<string?> MergeAsync(string repositoryRoot, int number, string method, string? headCommit = null)
    {
        var flag = method switch
        {
            "squash" => "--squash",
            "rebase" => "--rebase",
            _ => "--merge",
        };
        await GhOrThrow(repositoryRoot, headCommit is null
            ? ["pr", "merge", number.ToString(), flag]
            : ["pr", "merge", number.ToString(), flag, "--match-head-commit", headCommit]);

        // The pull request is merged from here on. Reading the merge commit is a courtesy: if it fails (the network
        // went away), the merge is still reported as done, without its commit, and recorded by whoever asked for it.
        try
        {
            var json = await GhOrThrow(repositoryRoot, ["pr", "view", number.ToString(), "--json", "mergeCommit"]);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("mergeCommit", out var commit) && commit.ValueKind == JsonValueKind.Object
                && commit.TryGetProperty("oid", out var oid) && oid.ValueKind == JsonValueKind.String
                    ? oid.GetString()
                    : null;
        }
        catch (Exception e) when (e is GitException or JsonException)
        {
            return null;
        }
    }

    public Task CloseAsync(string repositoryRoot, int number, string comment) =>
        GhOrThrow(repositoryRoot, ["pr", "close", number.ToString(), "--comment", comment]);

    private static Task<(int ExitCode, string Stdout, string Stderr)> Gh(string cwd, string[] args, string? stdin = null) =>
        ProcessRunner.RunAsync("gh", cwd, args, stdin);

    private static async Task<string> GhOrThrow(string cwd, string[] args, string? stdin = null)
    {
        var (exitCode, stdout, stderr) = await Gh(cwd, args, stdin);
        return exitCode == 0
            ? stdout
            : throw new GitException($"gh {string.Join(' ', args.Take(2))} failed: {(stderr.Trim().Length > 0 ? stderr.Trim() : stdout)}");
    }
}
