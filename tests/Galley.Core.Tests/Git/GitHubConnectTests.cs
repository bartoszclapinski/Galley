using Galley.Core.Git;

namespace Galley.Core.Tests.Git;

/// <summary>gh is faked (no repository is ever created); git is real, with a bare repository standing in for GitHub.</summary>
public sealed class GitHubConnectTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "galley-connect-tests", Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_root, "project");
    private readonly List<string> _calls = [];

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        await Git(Repo, "init", "--quiet", "-b", "main");
        await Git(Repo, "config", "user.email", "owner@example.com");
        await Git(Repo, "config", "user.name", "Owner");
        await Commit(Repo, "a.txt", "first");
    }

    public Task DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);

    private static async Task Commit(string repo, string file, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(repo, file), message + "\n");
        await Git(repo, "add", "--all");
        await Git(repo, "commit", "--quiet", "-m", message);
    }

    private async Task<string> Bare(string name)
    {
        var path = Path.Combine(_root, name + ".git");
        Directory.CreateDirectory(path);
        await Git(path, "init", "--quiet", "--bare", "-b", "main");
        return path;
    }

    private GitHubConnect Fake(params (string Starts, int Exit, string Out, string Err)[] answers) => new((cwd, args) =>
    {
        var line = string.Join(' ', args);
        _calls.Add(line);
        var answer = answers.FirstOrDefault(a => line.StartsWith(a.Starts, StringComparison.Ordinal));
        return Task.FromResult(answer.Starts is null ? (1, "", "unexpected") : (answer.Exit, answer.Out, answer.Err));
    });

    [Fact]
    public async Task The_account_says_who_gh_works_as_or_what_to_do_first()
    {
        var ok = await Fake(("api user --jq", 0, "bob\n", ""), ("api user/orgs", 0, "acme\nnotes-team\n", "")).AccountAsync(Repo);
        Assert.Equal(("bob", (string?)null), (ok.Account, ok.Problem));
        Assert.Equal(["acme", "notes-team"], ok.Organizations);

        var loggedOut = await Fake(("api user", 4, "", "To get started with GitHub CLI, please run:  gh auth login")).AccountAsync(Repo);
        Assert.Equal(GitHubConnect.NotLoggedIn, loggedOut.Problem);
        Assert.Null(loggedOut.Account);

        var missing = await new GitHubConnect((_, _) => throw new GitException("Could not start gh")).AccountAsync(Repo);
        Assert.Equal(GitHubConnect.NotInstalled, missing.Problem);
    }

    [Fact]
    public async Task Creating_asks_gh_for_exactly_the_repository_the_owner_confirmed()
    {
        var name = await Fake(("repo create", 0, "https://github.com/bob/Markdock", "")).CreateAsync(Repo, "bob", "Markdock", isPrivate: true);

        Assert.Equal("bob/Markdock", name);
        Assert.Equal($"repo create bob/Markdock --private --source {Repo} --remote origin --push", Assert.Single(_calls));

        _calls.Clear();
        var taken = await Assert.ThrowsAsync<GitException>(() =>
            Fake(("repo create", 1, "", "GraphQL: Name already exists on this account (createRepository)")).CreateAsync(Repo, "bob", "Markdock", isPrivate: false));
        Assert.Contains("already exists on GitHub", taken.Message);
        Assert.Contains("--public", Assert.Single(_calls));

        await Assert.ThrowsAsync<GitException>(() => Fake().CreateAsync(Repo, "bob", "my notes", isPrivate: true)); // space: refused before gh
        Assert.Single(_calls);
    }

    [Fact]
    public async Task Nothing_goes_to_GitHub_before_the_first_commit_or_when_origin_is_set()
    {
        var fresh = Path.Combine(_root, "fresh");
        Directory.CreateDirectory(fresh);
        await Git(fresh, "init", "--quiet", "-b", "main");
        await Assert.ThrowsAsync<GitException>(() => Fake(("repo create", 0, "", "")).CreateAsync(fresh, "bob", "fresh", true));

        await Git(Repo, "remote", "add", "origin", "https://github.com/bob/other.git");
        var connected = await Assert.ThrowsAsync<GitException>(() => Fake(("repo create", 0, "", "")).CreateAsync(Repo, "bob", "x", true));
        Assert.Contains("connected already", connected.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task An_empty_remote_gets_the_branch_pushed()
    {
        var remote = await Bare("empty");

        await GitHubConnect.AttachOriginAsync(Repo, remote);

        Assert.Equal(await Git(Repo, "rev-parse", "HEAD"), await Git(remote, "rev-parse", "main"));
        Assert.Equal("origin/main", await Git(Repo, "rev-parse", "--abbrev-ref", "main@{upstream}"));
    }

    [Fact]
    public async Task A_remote_on_the_same_line_is_accepted_and_our_missing_commits_are_pushed()
    {
        var remote = await Bare("behind");
        await Git(Repo, "push", "--quiet", remote, "main");
        await Commit(Repo, "b.txt", "second"); // the remote lacks this one

        await GitHubConnect.AttachOriginAsync(Repo, remote);

        Assert.Equal(await Git(Repo, "rev-parse", "HEAD"), await Git(remote, "rev-parse", "main"));
    }

    [Fact]
    public async Task A_remote_with_an_unrelated_history_is_refused_and_origin_taken_off_again()
    {
        var remote = await Bare("foreign");
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        await Git(other, "init", "--quiet", "-b", "main");
        await Git(other, "config", "user.email", "x@example.com");
        await Git(other, "config", "user.name", "X");
        await Commit(other, "z.txt", "someone else's");
        await Git(other, "push", "--quiet", remote, "main");
        var theirs = await Git(remote, "rev-parse", "main");

        var refused = await Assert.ThrowsAsync<GitException>(() => GitHubConnect.AttachOriginAsync(Repo, remote));

        Assert.Contains("not part of this folder's history", refused.Message);
        Assert.Equal(theirs, await Git(remote, "rev-parse", "main")); // untouched
        Assert.Null((await ProjectFolder.InspectAsync(Repo)).Origin);
    }

    [Fact]
    public async Task Connecting_takes_only_a_GitHub_address()
    {
        await Assert.ThrowsAsync<GitException>(() => GitHubConnect.ConnectAsync(Repo, "https://gitlab.com/bob/x.git"));
        Assert.Null((await ProjectFolder.InspectAsync(Repo)).Origin);
    }
}
