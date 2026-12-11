using System.Runtime.CompilerServices;
using Galley.Core.Agents;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Review;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Core.Tests.Runs;

/// <summary>With real git: the project's setup makes a new worktree buildable before the agent starts, and stops the run when it cannot.</summary>
public sealed class SetupTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("galley-setup-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var file in new DirectoryInfo(_home).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            file.Attributes = FileAttributes.Normal;
        }

        Directory.Delete(_home, recursive: true);
    }

    private async Task<string> RepoAsync()
    {
        var repo = Directory.CreateDirectory(Path.Combine(_home, "repo")).FullName;
        await GitCli.RunAsync(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a");
        File.WriteAllText(Path.Combine(repo, ".gitignore"), "deps/\n");
        await GitCli.RunAsync(repo, "add", "-A");
        await GitCli.RunAsync(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-qm", "a");
        return repo;
    }

    private async Task<(List<RunEvent> Events, Agent Agent)> RunAsync(Setup setup, ContinueRun? resume = null, string? worktree = null)
    {
        var repo = Directory.Exists(Path.Combine(_home, "repo")) ? Path.Combine(_home, "repo") : await RepoAsync();
        var agent = new Agent();
        var log = await SqliteEventLog.OpenAsync(Path.Combine(_home, "galley.sqlite"));
        var coordinator = new RunCoordinator(log, agent, new GitWorktrees(Path.Combine(_home, "worktrees")), _home, checks: setup);
        var ticket = new Ticket { Id = "T-1", Title = "t", Intent = ["x"], Body = "b" };
        var events = new List<RunEvent>();
        await foreach (var stored in coordinator.RunAsync(ticket, new RunSettings { WorkingDirectory = repo, Setup = "install", Continue = resume }))
        {
            events.Add(stored.Event);
        }

        return (events, agent);
    }

    [Fact]
    public async Task The_agent_starts_in_a_worktree_the_setup_prepared_and_nothing_of_it_is_committed()
    {
        var (events, agent) = await RunAsync(new Setup(Deps));

        Assert.True(Assert.Single(events.OfType<SetupFinished>()).Passed);
        Assert.True(agent.SawDeps);
        Assert.Contains("Galley ran the project's setup `install`", agent.Prompt);
        Assert.Equal(RunOutcome.Completed, events.OfType<RunFinished>().Single().Outcome);
        var path = events.OfType<WorktreeCreated>().Single().Path;
        Assert.Equal(".gitignore\na.txt\nwork.txt", (await GitCli.RunAsync(path, "ls-tree", "-r", "--name-only", "HEAD")).Replace("\r\n", "\n").Trim());
    }

    [Fact]
    public async Task A_failed_setup_ends_the_run_before_the_agent_costs_anything()
    {
        var (events, agent) = await RunAsync(new Setup(_ => 1));

        Assert.False(Assert.Single(events.OfType<SetupFinished>()).Passed);
        Assert.False(agent.Started);
        var finished = events.OfType<RunFinished>().Single();
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("setup `install` failed", finished.Error);
    }

    [Fact]
    public async Task A_setup_that_leaves_files_git_would_commit_ends_the_run_and_names_them()
    {
        var (events, agent) = await RunAsync(new Setup(path =>
        {
            File.WriteAllText(Path.Combine(path, "lock.json"), "{}");
            return 0;
        }));

        Assert.False(agent.Started);
        var finished = events.OfType<RunFinished>().Single();
        Assert.Equal(RunOutcome.Failed, finished.Outcome);
        Assert.Contains("left files git does not ignore (lock.json)", finished.Error);
    }

    [Fact]
    public async Task A_later_round_works_in_the_same_worktree_and_does_not_set_up_again()
    {
        var setup = new Setup(Deps);
        var (first, _) = await RunAsync(setup);
        var created = first.OfType<WorktreeCreated>().Single();
        var resume = new ContinueRun
        {
            PreviousRunId = "r1", Round = 2,
            Workspace = new RunWorkspace(created.RepositoryRoot, created.Path, created.Branch, created.BaseRef, created.BaseCommit, created.BaseBranch),
        };

        var (second, agent) = await RunAsync(setup, resume);

        Assert.Empty(second.OfType<SetupFinished>());
        Assert.Equal(1, setup.Runs);
        Assert.True(agent.Started);
    }

    [Fact]
    public void The_reviewer_reads_the_agents_report_that_becomes_the_pull_requests_description()
    {
        var ticket = new Ticket { Id = "T-1", Title = "t", Intent = ["The cause is named in the PR description"], Body = "b" };

        var prompt = IntentReview.BuildPrompt(ticket, "diff", null, report: "Root cause: prebuilds/ was excluded.");

        Assert.Contains("Root cause: prebuilds/ was excluded.", prompt);
        Assert.Contains("goes into the pull request's description", prompt);
        Assert.DoesNotContain("The agent's report", IntentReview.BuildPrompt(ticket, "diff", null));
    }

    private static int Deps(string worktree)
    {
        Directory.CreateDirectory(Path.Combine(worktree, "deps", "lib"));
        File.WriteAllText(Path.Combine(worktree, "deps", "lib", "x.js"), "x");
        return 0;
    }

    /// <summary>Runs "install" by calling <paramref name="act"/> in the worktree; its result is the exit code.</summary>
    private sealed class Setup(Func<string, int> act) : ICheckRunner
    {
        public int Runs;

        public Task<CheckFinished> RunAsync(string runId, string command, string workingDirectory, CancellationToken cancellationToken = default)
        {
            Runs++;
            var code = act(workingDirectory) == 1 ? 1 : 0;
            return Task.FromResult(new CheckFinished { RunId = runId, Command = command, Passed = code == 0, ExitCode = code, Output = code == 0 ? "" : "npm ERR! missing lockfile" });
        }
    }

    private sealed class Agent : IAgentAdapter
    {
        public string Name => "fake";
        public string Prompt = "";
        public bool Started, SawDeps;

        public async IAsyncEnumerable<RunEvent> RunAsync(AgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Started = true;
            Prompt = request.Prompt;
            SawDeps = Directory.Exists(Path.Combine(request.WorkingDirectory, "deps"));
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "work.txt"), "w" + DateTime.UtcNow.Ticks, cancellationToken);
            yield return new RunFinished { RunId = request.RunId, Outcome = RunOutcome.Completed };
        }
    }
}
