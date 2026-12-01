using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;

namespace Galley.Core.Tests.Git;

/// <summary>Real git on a throwaway repository: branches that conflict, merge cleanly, or are still being worked on.</summary>
public sealed class OverlapTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "galley-overlap-tests", Guid.NewGuid().ToString("N"));
    private string Repo => Path.Combine(_root, "repo");
    private string _base = "";

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Repo);
        await Git(Repo, "init", "--quiet", "-b", "main");
        await Git(Repo, "config", "user.email", "owner@example.com");
        await Git(Repo, "config", "user.name", "Owner");
        await File.WriteAllTextAsync(Path.Combine(Repo, "calc.py"), "def add(a, b):\n    return a + b\n\n\n\n\ndef end():\n    pass\n");
        await File.WriteAllTextAsync(Path.Combine(Repo, "notes.txt"), "notes\n");
        await Git(Repo, "add", "--all");
        await Git(Repo, "commit", "--quiet", "-m", "init");
        _base = await Git(Repo, "rev-parse", "main");

        await Branch("galley/a", "calc.py", "def add(a, b):\n    return a + b + 0\n\n\n\n\ndef end():\n    pass\n"); // first line changed
        await Branch("galley/b", "calc.py", "def add(a, b):\n    return b + a\n\n\n\n\ndef end():\n    pass\n"); // same line, differently: conflict
        await Branch("galley/c", "calc.py", "def add(a, b):\n    return a + b\n\n\n\n\ndef end():\n    return None\n"); // same file, far away: clean
        await Branch("galley/d", "notes.txt", "other notes\n"); // another file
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

    private async Task Branch(string name, string file, string content)
    {
        await Git(Repo, "checkout", "--quiet", "-b", name, "main");
        await File.WriteAllTextAsync(Path.Combine(Repo, file), content);
        await Git(Repo, "commit", "--quiet", "-am", name);
        await Git(Repo, "checkout", "--quiet", "main");
    }

    private PlanItem Item(string ticket, string branch, TicketState state = TicketState.NeedsYou, string? worktree = null) => new()
    {
        TicketId = ticket, Title = ticket, State = state,
        LatestRun = new RunSummary
        {
            RunId = "run-" + ticket, TicketId = ticket, TicketTitle = ticket, Agent = "claude-code", WorkingDirectory = Repo,
            RepositoryRoot = Repo, Branch = branch, BaseCommit = _base, BaseBranch = "main", WorktreePath = worktree,
            StartedAt = DateTimeOffset.UtcNow, Status = state == TicketState.Running ? RunStatus.Running : RunStatus.Completed,
        },
    };

    [Fact]
    public async Task Same_line_conflicts_same_file_elsewhere_merges_cleanly_other_files_do_not_overlap()
    {
        var map = await new OverlapDetector().FindAsync([Item("A", "galley/a"), Item("B", "galley/b"), Item("C", "galley/c"), Item("D", "galley/d")]);

        Assert.Equal(["calc.py"], map.Work("A")!.Files);
        var ab = Assert.Single(map.Overlaps, o => o.TicketA == "A" && o.TicketB == "B");
        Assert.Equal(["calc.py"], ab.ConflictFiles);
        Assert.True(ab.Conflicts);
        var ac = Assert.Single(map.Overlaps, o => o.TicketA == "A" && o.TicketB == "C");
        Assert.Empty(ac.ConflictFiles!);
        Assert.DoesNotContain(map.Overlaps, o => o.TicketA == "D" || o.TicketB == "D");
        Assert.Equal(3, map.Overlaps.Count); // A-B, A-C, B-C
    }

    [Fact]
    public async Task A_ticket_that_cannot_be_compared_stays_on_the_map_marked_as_not_compared()
    {
        // Its branch is gone (deleted by hand, a damaged repository): "could not tell" must not read as "no overlaps".
        var map = await new OverlapDetector().FindAsync([Item("A", "galley/a"), Item("X", "galley/no-such-branch")]);

        Assert.Equal(["A", "X"], map.Open.Select(w => w.TicketId));
        Assert.Null(map.Work("A")!.NotCompared);
        Assert.NotNull(map.Work("X")!.NotCompared);
        Assert.Empty(map.Work("X")!.BaseConflicts); // empty here means unknown, which NotCompared says
    }

    [Fact]
    public async Task Done_and_planned_tickets_are_not_open_work()
    {
        var map = await new OverlapDetector().FindAsync([Item("A", "galley/a", TicketState.Done), Item("B", "galley/b"), Item("P", "galley/c", TicketState.Planned)]);

        Assert.Equal(["B"], map.Open.Select(w => w.TicketId));
        Assert.Empty(map.Overlaps);
    }

    [Fact]
    public async Task A_running_ticket_is_seen_live_from_its_worktree_but_not_merge_tested()
    {
        var worktree = Path.Combine(_root, "wt");
        await Git(Repo, "worktree", "add", "--quiet", "-b", "galley/live", worktree, "main");
        await File.WriteAllTextAsync(Path.Combine(worktree, "calc.py"), "changed while running\n");
        await File.WriteAllTextAsync(Path.Combine(worktree, "new.py"), "x = 1\n");

        var map = await new OverlapDetector().FindAsync([Item("L", "galley/live", TicketState.Running, worktree), Item("A", "galley/a")]);

        Assert.Equal(["calc.py", "new.py"], map.Work("L")!.Files.Order());
        var overlap = Assert.Single(map.Overlaps);
        Assert.Null(overlap.ConflictFiles); // not tested while one is still running
    }

    [Fact]
    public async Task A_branch_that_no_longer_merges_into_the_base_is_marked()
    {
        await Git(Repo, "merge", "--quiet", "--no-edit", "galley/a"); // A was merged into main

        var map = await new OverlapDetector().FindAsync([Item("B", "galley/b"), Item("C", "galley/c")]);

        Assert.Equal(["calc.py"], map.Work("B")!.BaseConflicts);
        Assert.Empty(map.Work("C")!.BaseConflicts);
    }

    [Fact]
    public async Task A_base_that_moved_on_the_remote_is_fetched_before_it_is_compared_with()
    {
        // The repository gets a remote; then someone merges a change there (as a pull request merged on GitHub does).
        var origin = Path.Combine(_root, "origin.git");
        var other = Path.Combine(_root, "other");
        await Git(_root, "clone", "--quiet", "--bare", Repo, origin);
        await Git(Repo, "remote", "add", "origin", origin);
        await Git(Repo, "fetch", "--quiet", "origin");
        await Git(_root, "clone", "--quiet", origin, other);
        await Git(other, "config", "user.email", "owner@example.com");
        await Git(other, "config", "user.name", "Owner");
        await File.WriteAllTextAsync(Path.Combine(other, "calc.py"), "def add(a, b):\n    return int(a) + int(b)\n\n\n\n\ndef end():\n    pass\n");
        await Git(other, "commit", "--quiet", "-am", "merged on the remote");
        await Git(other, "push", "--quiet", "origin", "main");

        var map = await new OverlapDetector().FindAsync([Item("A", "galley/a"), Item("D", "galley/d")]);

        Assert.Equal(["calc.py"], map.Work("A")!.BaseConflicts); // seen only because origin/main was fetched
        Assert.Empty(map.Work("D")!.BaseConflicts);
    }

    private static OpenWork Work(string id, bool ready, int size, int minutes = 0) => new(id, id, new RunSummary
    {
        RunId = id, TicketId = id, TicketTitle = id, Agent = "a", WorkingDirectory = "/p", StartedAt = DateTimeOffset.UnixEpoch.AddMinutes(minutes),
        Status = RunStatus.Completed, Insertions = size,
        Check = new CheckFinished { RunId = id, Command = "t", Passed = ready },
    }, ["f"], []);

    [Fact]
    public void The_ready_ticket_merges_first_then_the_smaller_then_the_older()
    {
        var conflict = new Overlap("A", "B", ["f"], ["f"]);

        Assert.Equal("B", new OverlapMap([Work("A", false, 1), Work("B", true, 50)], [conflict]).MergeFirst(conflict));
        Assert.Equal("B", new OverlapMap([Work("A", true, 50), Work("B", true, 5)], [conflict]).MergeFirst(conflict));
        Assert.Equal("A", new OverlapMap([Work("A", true, 5, 1), Work("B", true, 5, 2)], [conflict]).MergeFirst(conflict));
        Assert.Null(new OverlapMap([Work("A", true, 5), Work("B", true, 5)], [new Overlap("A", "B", ["f"], [])]).MergeFirst(new Overlap("A", "B", ["f"], [])));
    }

    [Fact]
    public void One_merge_order_agrees_with_every_pair_and_leaves_out_tickets_without_conflicts()
    {
        var works = new[] { Work("A", true, 27), Work("B", true, 195), Work("C", true, 0), Work("D", false, 3), Work("E", true, 1) };
        var overlaps = new[] { new Overlap("A", "B", ["f"], ["f"]), new Overlap("A", "C", ["f"], ["f"]), new Overlap("B", "C", ["f"], ["f"]), new Overlap("C", "D", ["f"], ["f"]), new Overlap("A", "E", ["f"], []) };
        var map = new OverlapMap(works, overlaps);

        var order = map.MergeOrder();

        Assert.Equal(["C", "A", "B", "D"], order); // ready by size, then the one not ready; E only overlaps cleanly
        foreach (var pair in overlaps.Where(o => o.Conflicts))
        {
            var first = map.MergeFirst(pair)!;
            Assert.True(order.ToList().IndexOf(first) < order.ToList().IndexOf(pair.Other(first)));
        }
    }

    private static Task<string> Git(string dir, params string[] args) => GitCli.RunAsync(dir, args);
}
