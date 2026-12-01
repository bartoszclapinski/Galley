using Galley.Core;
using Galley.Core.Events;
using Galley.Core.Git;
using Galley.Core.Runs;
using Galley.Core.Tickets;

namespace Galley.Cli;

/// <summary><c>galley clean</c>: shows what can be cleaned up in a project, and removes it only with --yes.</summary>
public static class CleanCommand
{
    private const string Usage = """
        usage: galley clean [--cwd <dir>] [--yes]

        Lists what can be cleaned up in the project: worktrees of merged or dropped tickets and of evaluation
        runs, merged branches and evaluation branches. A dropped ticket keeps its branch; tickets that run or
        wait for your decision are never touched; branches on GitHub are left alone.
        Nothing is removed without --yes.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        var projectPath = Directory.GetCurrentDirectory();
        var yes = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--cwd" when i + 1 < args.Length: projectPath = Path.GetFullPath(args[++i]); break;
                case "--yes": yes = true; break;
                default: Console.Error.WriteLine(Usage); return 2;
            }
        }

        var eventLog = await SqliteEventLog.OpenAsync(GalleyPaths.EventLog);
        var projection = new RunsProjection();
        await foreach (var stored in eventLog.ReadAfterAsync(0))
        {
            projection.Apply(stored);
        }

        var runs = projection.Runs.Where(r => Plan.BelongsTo(r, projectPath)).ToList();
        var items = Plan.Build(await TicketStore.LoadAsync(projectPath), runs, HostProcess.IsAlive);
        var plan = await CleanupPlan.InspectAsync(CleanupPlan.Build(items, runs, agentRecords: AgentFactory.SessionRecords));
        if (plan.Count == 0)
        {
            Console.WriteLine("Nothing to clean up.");
            return 0;
        }

        foreach (var item in plan)
        {
            Console.WriteLine($"  {CleanupPlan.Size(item.Bytes),8}  {item.WorktreePath}  ({item.Reason}{(item.DeleteBranch ? $"; delete branch {item.Branch}" : $"; keep branch {item.Branch}")})");
            foreach (var records in item.AgentRecords)
            {
                Console.WriteLine($"            + the agent's session record {records}");
            }
        }

        Console.WriteLine($"Total: {CleanupPlan.Describe(plan)}.");
        if (CleanupPlan.Warnings(plan) is { Length: > 0 } warnings)
        {
            Console.WriteLine($"Note: {warnings.Trim()}");
        }
        if (!yes)
        {
            Console.WriteLine("Nothing was removed. Run again with --yes to remove it.");
            return 0;
        }

        var problems = await new CleanupActions(eventLog).RunAsync(plan, "cli");
        foreach (var problem in problems)
        {
            Console.Error.WriteLine($"  could not remove {problem}");
        }

        Console.WriteLine(problems.Count == 0 ? "Removed." : $"Removed, except {problems.Count} item(s) above.");
        return problems.Count == 0 ? 0 : 1;
    }
}
