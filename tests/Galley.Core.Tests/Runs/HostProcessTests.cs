using Galley.Core.Runs;

namespace Galley.Core.Tests.Runs;

public sealed class HostProcessTests
{
    private static RunSummary Run(int? pid, TimeSpan lastEventAgo) => new()
    {
        RunId = "r", TicketId = "T", TicketTitle = "T", Agent = "claude-code", WorkingDirectory = "/p",
        StartedAt = DateTimeOffset.UtcNow.AddDays(-3), LastEventAt = DateTimeOffset.UtcNow - lastEventAgo, HostProcessId = pid,
    };

    [Fact]
    public void A_run_without_a_recorded_host_counts_as_alive_only_while_events_keep_coming()
    {
        Assert.True(HostProcess.IsAlive(Run(null, TimeSpan.FromMinutes(5))));
        Assert.False(HostProcess.IsAlive(Run(null, TimeSpan.FromDays(2)))); // an old log entry, not a run that is still going
    }

    [Fact]
    public void A_run_whose_host_process_is_gone_is_not_alive()
    {
        Assert.False(HostProcess.IsAlive(Run(int.MaxValue - 7, TimeSpan.FromSeconds(1))));
    }
}
