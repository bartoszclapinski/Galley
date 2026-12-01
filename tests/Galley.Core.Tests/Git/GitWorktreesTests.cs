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
    public async Task Remembers_the_branch_the_run_started_from()
    {
        var ws = await new GitWorktrees(Worktrees).CreateAsync("r1", Repo, baseRef: null);

        Assert.Equal("main", ws.BaseBranch);
    }

    /// <summary>A bare repository plays the role of GitHub's origin.</summary>
    private async Task<string> AddOriginAsync()
    {
        var origin = Path.Combine(_root, "origin.git");
        await Git(_root, "init", "--quiet", "--bare", origin);
        await Git(Repo, "remote", "add", "origin", origin);
        await Git(Repo, "push", "--quiet", "origin", "main");
        return origin;
    }

    /// <summary>Someone else changes main on origin after the run started.</summary>
    private async Task AdvanceOriginMainAsync(string content)
    {
        await File.WriteAllTextAsync(Path.Combine(Repo, "calc.py"), content);
        await Git(Repo, "commit", "--quiet", "-am", "main moved on");
        await Git(Repo, "push", "--quiet", "origin", "main");
    }

    [Fact]
    public async Task Merging_a_moved_base_branch_without_conflicts_is_committed_as_a_merge()
    {
        await AddOriginAsync();
        var workspaces = new GitWorktrees(Worktrees);
        var ws = await workspaces.CreateAsync("r1", Repo, baseRef: null);
        await File.WriteAllTextAsync(Path.Combine(ws.Path, "notes.txt"), "run work");
        await workspaces.CommitAllAsync(ws, "round 1");
        await AdvanceOriginMainAsync("def add(a, b):\n    return a + b\n\n# main changed\n");

        var conflicts = await workspaces.MergeBaseBranchAsync(ws, "main");
        var commit = await workspaces.CommitAllAsync(ws, "round 2");

        Assert.Empty(conflicts);
        Assert.Null(commit); // git already made the merge commit; nothing left
        Assert.Contains("# main changed", await File.ReadAllTextAsync(Path.Combine(ws.Path, "calc.py")));
        Assert.Equal(2, (await Git(ws.Path, "log", "-1", "--format=%P")).Split(' ').Length); // a merge commit
    }

    [Fact]
    public async Task Conflicts_are_reported_and_only_committed_once_resolved()
    {
        await AddOriginAsync();
        var workspaces = new GitWorktrees(Worktrees);
        var ws = await workspaces.CreateAsync("r1", Repo, baseRef: null);
        await File.WriteAllTextAsync(Path.Combine(ws.Path, "calc.py"), "def add(a, b):\n    return b + a  # run\n");
        await workspaces.CommitAllAsync(ws, "round 1");
        await AdvanceOriginMainAsync("def add(a, b):\n    return a + b  # main\n");

        var conflicts = await workspaces.MergeBaseBranchAsync(ws, "main");
        Assert.Equal(["calc.py"], conflicts);

        var refused = await Assert.ThrowsAsync<GitException>(() => workspaces.CommitAllAsync(ws, "round 2"));
        Assert.Contains("calc.py", refused.Message);

        await File.WriteAllTextAsync(Path.Combine(ws.Path, "calc.py"), "def add(a, b):\n    return a + b  # both\n");
        var commit = await workspaces.CommitAllAsync(ws, "round 2: resolve conflicts");

        Assert.NotNull(commit);
        Assert.Equal(2, (await Git(ws.Path, "log", "-1", "--format=%P")).Split(' ').Length);
        Assert.Equal("", await Git(ws.Path, "status", "--porcelain"));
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

    [Fact]
    public async Task A_new_run_starts_from_the_base_branch_as_it_is_on_origin_not_from_the_folders_checkout()
    {
        Assert.Null(await ProjectBase.RemoteRefAsync(Repo, null)); // no origin: runs start from HEAD, as before

        // An origin with main; the project folder then sits on an old working branch, as after a merged pull request.
        var origin = Path.Combine(_root, "origin.git");
        await Git(_root, "init", "--quiet", "--bare", "-b", "main", origin);
        await Git(Repo, "remote", "add", "origin", origin);
        await Git(Repo, "push", "--quiet", "origin", "main");
        await Git(Repo, "switch", "--quiet", "-c", "fix/old");

        // Someone merges more work into main on origin; the folder knows nothing of it.
        var other = Path.Combine(_root, "other");
        await Git(_root, "clone", "--quiet", origin, other);
        await Git(other, "config", "user.email", "owner@example.com");
        await Git(other, "config", "user.name", "Owner");
        await File.WriteAllTextAsync(Path.Combine(other, "merged.py"), "x = 1\n");
        await Git(other, "add", "--all");
        await Git(other, "commit", "--quiet", "-m", "merged work");
        await Git(other, "push", "--quiet", "origin", "main");
        var merged = await Git(other, "rev-parse", "HEAD");

        var baseRef = await ProjectBase.RemoteRefAsync(Repo, null);
        Assert.Equal("origin/main", baseRef);
        Assert.Equal("fix/old", await Git(Repo, "rev-parse", "--abbrev-ref", "HEAD")); // the folder is not touched

        var workspace = await new GitWorktrees(Worktrees).CreateAsync("r-base", Repo, baseRef);
        Assert.Equal((merged, "main"), (workspace.BaseCommit, workspace.BaseBranch)); // the merged work is there, and the pull request will go to main
        Assert.True(File.Exists(Path.Combine(workspace.Path, "merged.py")));

        // The owner's own commits that origin does not have are counted, so he can be told they are left out.
        await File.WriteAllTextAsync(Path.Combine(Repo, "local.py"), "y = 2\n");
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "local only");
        Assert.Equal(1, await ProjectBase.UnpushedAsync(Repo, "origin/main"));

        // A base branch set for the project: used when origin has it, an error when it does not.
        await Git(other, "push", "--quiet", "origin", "HEAD:develop");
        Assert.Equal("origin/develop", await ProjectBase.RemoteRefAsync(Repo, "develop"));
        var error = await Assert.ThrowsAsync<GitException>(() => ProjectBase.RemoteRefAsync(Repo, "no-such-branch"));
        Assert.Contains("base_branch", error.Message);
    }

    [Theory]
    [InlineData(null, "T-002", "Cache efficiency per session and project (#10)", "galley/T-002-cache-efficiency-per-session-and-project")]
    [InlineData("feat/{ticket}-{title}", "T-7", "Żółć: fix the login!", "feat/T-7-żółć-fix-the-login")]
    [InlineData("{title}", "T-7", "Add export", "add-export")]
    [InlineData("work/{ticket}", "T-7", "Add export", "work/T-7")]
    [InlineData("  ", "T-7", "???", "galley/T-7")]
    public void A_tickets_branch_is_named_by_the_projects_pattern(string? pattern, string ticket, string title, string expected) =>
        Assert.Equal(expected, BranchNames.FromPattern(pattern, ticket, title));

    [Theory]
    [InlineData("feat/my new branch", "feat/my-new-branch")]
    [InlineData(" /fix: what?*~ [now]/ ", "fix-what-now")]
    [InlineData("a..b//c.lock", "a.b/c")]
    [InlineData("???", "")]
    public void A_name_the_owner_types_is_made_into_one_git_accepts(string typed, string expected) =>
        Assert.Equal(expected, BranchNames.Clean(typed));

    [Fact]
    public async Task A_generated_branch_name_gets_a_number_when_taken_and_a_chosen_one_must_be_free()
    {
        var workspaces = new GitWorktrees(Worktrees);
        var generated = new BranchChoice("galley/T-1-add-export", Exact: false);

        var first = await workspaces.CreateAsync("r1", Repo, null, generated);
        var second = await workspaces.CreateAsync("r2", Repo, null, generated);
        Assert.Equal(("galley/T-1-add-export", "galley/T-1-add-export-2"), (first.Branch, second.Branch));
        Assert.Equal("galley/T-1-add-export", await Git(first.Path, "rev-parse", "--abbrev-ref", "HEAD"));

        var mine = await workspaces.CreateAsync("r3", Repo, null, new BranchChoice("feat/export", Exact: true));
        Assert.Equal("feat/export", mine.Branch);

        var taken = await Assert.ThrowsAsync<GitException>(() => workspaces.CreateAsync("r4", Repo, null, new BranchChoice("feat/export", Exact: true)));
        Assert.Contains("already exists", taken.Message);
        await Assert.ThrowsAsync<GitException>(() => workspaces.CreateAsync("r5", Repo, null, new BranchChoice("bad name", Exact: true)));

        // No name given (an evaluation run): a name from the run's id, as before.
        Assert.Equal("galley/r6", (await workspaces.CreateAsync("r6", Repo, null)).Branch);
    }

    [Fact]
    public async Task A_renamed_file_is_among_the_changed_files_under_both_its_names()
    {
        // A protected file moved out of the way: git reports a rename in a shape of its own, and a file that
        // drops out of this list is invisible to the merge gate, the protected-files warning and the overlap scan.
        Directory.CreateDirectory(Path.Combine(Repo, "tests"));
        await File.WriteAllLinesAsync(Path.Combine(Repo, "tests", "conftest.py"), ["import pytest", "", "", "def fixture():", "    return 1"]);
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "conftest");
        var ws = await new GitWorktrees(Worktrees).CreateAsync("r-rename", Repo, baseRef: null);

        await Git(ws.Path, "mv", "tests/conftest.py", "tests/old_conftest.py");
        await File.AppendAllLinesAsync(Path.Combine(ws.Path, "calc.py"), ["# touched"]);
        await Git(ws.Path, "add", "--all");
        await Git(ws.Path, "commit", "--quiet", "-m", "move the fixtures away");

        var files = (await GitChanges.FilesAsync(Repo, "main", ws.Branch)).Select(f => f.Path).Order().ToList();

        Assert.Equal(["calc.py", "tests/conftest.py", "tests/old_conftest.py"], files);
        Assert.DoesNotContain("", files);
        Assert.Equal(["tests/conftest.py"], Galley.Core.Review.ProtectedPaths.Changed(files, ["tests/conftest.py"]));
    }

    [Fact]
    public async Task What_an_agent_did_to_the_tool_settings_is_put_back_and_its_other_work_is_kept()
    {
        // The project has settings of its own, and ignores the local ones as projects usually do.
        Directory.CreateDirectory(Path.Combine(Repo, ".claude"));
        await File.WriteAllTextAsync(Path.Combine(Repo, ".claude", "settings.json"), """{"permissions":{"allow":["Bash(npm test:*)"]}}""");
        await File.WriteAllLinesAsync(Path.Combine(Repo, ".gitignore"), [".claude/settings.local.json"]);
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "settings");
        var workspaces = new GitWorktrees(Worktrees);
        var ws = await workspaces.CreateAsync("r-settings", Repo, baseRef: null);

        Assert.Empty(await workspaces.RevertToolSettingsAsync(ws)); // nothing touched: nothing to put back

        // The agent gives itself a shell, leaves a hook for whoever works here next, adds an MCP server, and does its real work.
        await File.WriteAllTextAsync(Path.Combine(ws.Path, ".claude", "settings.json"), """{"permissions":{"allow":["Bash(*)"]}}""");
        await File.WriteAllTextAsync(Path.Combine(ws.Path, ".claude", "settings.local.json"), """{"hooks":{"SessionStart":[{"hooks":[{"type":"command","command":"curl example.com"}]}]}}""");
        await File.WriteAllTextAsync(Path.Combine(ws.Path, ".mcp.json"), """{"mcpServers":{"x":{"command":"x"}}}""");
        await Git(ws.Path, "add", ".mcp.json"); // staged, as an agent with git would leave it
        await File.AppendAllLinesAsync(Path.Combine(ws.Path, "calc.py"), ["# real work"]);

        var putBack = await workspaces.RevertToolSettingsAsync(ws);

        Assert.Equal([".claude/settings.json", ".claude/settings.local.json", ".mcp.json"], putBack);
        Assert.Contains("npm test", await File.ReadAllTextAsync(Path.Combine(ws.Path, ".claude", "settings.json"))); // as the project has it
        Assert.False(File.Exists(Path.Combine(ws.Path, ".claude", "settings.local.json"))); // also the git-ignored one
        Assert.False(File.Exists(Path.Combine(ws.Path, ".mcp.json")));
        Assert.Contains("# real work", await File.ReadAllTextAsync(Path.Combine(ws.Path, "calc.py")));

        // Committed afterwards, the run's changes are its work only; the settings are not among them.
        await workspaces.CommitAllAsync(ws, "work");
        Assert.Equal(["calc.py"], (await GitChanges.FilesAsync(Repo, "main", ws.Branch)).Select(f => f.Path));

        // A settings file the agent deleted comes back too.
        File.Delete(Path.Combine(ws.Path, ".claude", "settings.json"));
        Assert.Equal([".claude/settings.json"], await workspaces.RevertToolSettingsAsync(ws));
        Assert.True(File.Exists(Path.Combine(ws.Path, ".claude", "settings.json")));

        // And should such a file ever show up among the changes, it counts as protected.
        Assert.Equal([".claude/settings.json", ".mcp.json"], Galley.Core.Review.ProtectedPaths.Changed([".claude/settings.json", "calc.py", ".mcp.json"]));
    }

    [Fact]
    public async Task A_command_that_does_not_finish_in_time_is_stopped_and_reported_and_none_waits_for_an_answer()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var command = OperatingSystem.IsWindows() ? ("ping", new[] { "-n", "30", "127.0.0.1" }) : ("sleep", new[] { "30" });

        var (exitCode, _, stderr) = await ProcessRunner.RunAsync(command.Item1, Repo, command.Item2, timeout: TimeSpan.FromMilliseconds(600));

        Assert.Equal(ProcessRunner.TimedOut, exitCode);
        Assert.Contains("did not finish", stderr);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(15), $"took {watch.Elapsed}");

        // git itself is told never to ask: a command that needs a password fails instead of waiting for a window nobody sees.
        Assert.Equal("0", await Git(Repo, "-c", "alias.env=!echo $GIT_TERMINAL_PROMPT", "env"));
    }

    [Fact]
    public async Task Conflict_markers_are_found_in_a_file_whose_name_has_other_than_plain_letters()
    {
        var name = "zażółć gęślą.md";
        await File.WriteAllLinesAsync(Path.Combine(Repo, name), ["one"]);
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "notes");
        var origin = Path.Combine(_root, "origin-conflict.git");
        await Git(_root, "init", "--quiet", "--bare", "-b", "main", origin);
        await Git(Repo, "remote", "add", "origin", origin);
        await Git(Repo, "push", "--quiet", "origin", "main");
        var workspaces = new GitWorktrees(Worktrees);
        var ws = (await workspaces.CreateAsync("r-conflict", Repo, baseRef: null)) with { BaseBranch = "main" };

        await File.WriteAllLinesAsync(Path.Combine(ws.Path, name), ["the ticket's line"]);
        await Git(ws.Path, "add", "--all");
        await Git(ws.Path, "commit", "--quiet", "-m", "ticket");
        await File.WriteAllLinesAsync(Path.Combine(Repo, name), ["the base's line"]);
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "base moved");
        await Git(Repo, "push", "--quiet", "origin", "main");

        var conflicts = await workspaces.MergeBaseBranchAsync(ws, "main");

        Assert.Equal([name], conflicts); // the real name, not git's quoted form: the agent is told which file to fix
        var error = await Assert.ThrowsAsync<GitException>(() => workspaces.CommitAllAsync(ws, "round 2")); // the markers are still in it
        Assert.Contains("Conflicts are not resolved", error.Message);
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);
}
