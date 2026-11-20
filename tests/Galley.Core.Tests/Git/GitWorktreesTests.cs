using Galley.Core.Git;

namespace Galley.Core.Tests.Git;

/// <summary>Uses real git on throwaway repositories in the temp directory.</summary>
public sealed class GitWorktreesTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "galley-git-tests", Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_root, "my repo");
    private string Worktrees => Path.Combine(_root, "worktrees");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        await Git(Repo, "init", "--quiet", "-b", "main");
        await Git(Repo, "config", "user.email", "owner@example.com");
        await Git(Repo, "config", "user.name", "Owner");
        await File.WriteAllTextAsync(Path.Combine(Repo, "calc.py"), "def add(a, b):\n    return a + b\n");
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "init");
    }

    public Task DisposeAsync()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git marks objects read-only
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Creates_a_worktree_on_its_own_branch_outside_the_repository()
    {
        var workspaces = new GitWorktrees(Worktrees);

        var ws = await workspaces.CreateAsync("T-1-run/a b", Repo, baseRef: null);

        Assert.Equal("galley/T-1-run-a-b", ws.Branch);
        Assert.Equal(Path.Combine(Worktrees, "my-repo", "T-1-run-a-b"), ws.Path);
        Assert.True(File.Exists(Path.Combine(ws.Path, "calc.py")));
        Assert.Equal(await Git(Repo, "rev-parse", "main"), ws.BaseCommit);
        Assert.Equal("galley/T-1-run-a-b", await Git(ws.Path, "branch", "--show-current"));
        Assert.Equal("main", await Git(Repo, "branch", "--show-current"));
    }

    [Fact]
    public async Task Commits_all_changes_on_the_run_branch_and_leaves_main_untouched()
    {
        var workspaces = new GitWorktrees(Worktrees);
        var ws = await workspaces.CreateAsync("r1", Repo, baseRef: null);
        var mainBefore = await Git(Repo, "rev-parse", "main");

        await File.AppendAllTextAsync(Path.Combine(ws.Path, "calc.py"), "\ndef sub(a, b):\n    return a - b\n");
        await File.WriteAllTextAsync(Path.Combine(ws.Path, "test_calc.py"), "import calc\n");
        var commit = await workspaces.CommitAllAsync(ws, "T-1: add sub");

        Assert.NotNull(commit);
        Assert.Equal(2, commit.FilesChanged);
        Assert.True(commit.Insertions >= 4);
        Assert.Equal(0, commit.Deletions);
        Assert.Equal(commit.Commit, await Git(Repo, "rev-parse", "galley/r1"));
        Assert.Equal("T-1: add sub", await Git(ws.Path, "log", "-1", "--format=%s"));
        Assert.Equal("Owner", await Git(ws.Path, "log", "-1", "--format=%an"));
        Assert.Equal(mainBefore, await Git(Repo, "rev-parse", "main"));
        Assert.Equal("", await Git(Repo, "status", "--porcelain"));
    }

    [Fact]
    public async Task Nothing_to_commit_returns_null()
    {
        var workspaces = new GitWorktrees(Worktrees);
        var ws = await workspaces.CreateAsync("r1", Repo, baseRef: null);

        Assert.Null(await workspaces.CommitAllAsync(ws, "nothing"));
    }

    [Fact]
    public async Task Two_runs_get_separate_worktrees_that_do_not_see_each_other()
    {
        var workspaces = new GitWorktrees(Worktrees);
        var a = await workspaces.CreateAsync("a", Repo, baseRef: null);
        var b = await workspaces.CreateAsync("b", Repo, baseRef: null);

        await File.WriteAllTextAsync(Path.Combine(a.Path, "only_a.txt"), "a");

        Assert.NotEqual(a.Path, b.Path);
        Assert.False(File.Exists(Path.Combine(b.Path, "only_a.txt")));
        Assert.False(File.Exists(Path.Combine(Repo, "only_a.txt")));
    }

    [Fact]
    public async Task A_directory_that_is_not_a_repository_is_rejected_clearly()
    {
        var plain = Path.Combine(_root, "plain");
        Directory.CreateDirectory(plain);

        var error = await Assert.ThrowsAsync<GitException>(() => new GitWorktrees(Worktrees).CreateAsync("r1", plain, null));

        Assert.Contains("Not a git repository", error.Message);
    }

    [Fact]
    public async Task An_unknown_base_ref_is_rejected()
    {
        await Assert.ThrowsAsync<GitException>(() => new GitWorktrees(Worktrees).CreateAsync("r1", Repo, "no-such-branch"));
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);
}
