using System.ComponentModel;
using System.Diagnostics;

namespace Galley.Core.Runs;

/// <summary>Checks whether the Galley process that started a run is still alive.</summary>
public static class HostProcess
{
    /// <summary>Runs recorded without their host's process id (old logs) count as alive only while events keep coming.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromHours(24);

    public static bool IsAlive(RunSummary run) =>
        run.HostProcessId is null ? DateTimeOffset.UtcNow - run.LastEventAt < SilenceLimit : IsAlive(run.HostProcessId, run.StartedAt);

    /// <summary>Whether process <paramref name="pid"/> is alive and was already running at <paramref name="startedAt"/>.</summary>
    public static bool IsAlive(int? pid, DateTimeOffset startedAt)
    {
        if (pid is null)
        {
            return true; // older records did not note their host; do not guess
        }

        try
        {
            using var process = Process.GetProcessById(pid.Value);
            // A process started after the run cannot be its host: the id was reused.
            return !process.HasExited && process.StartTime.ToUniversalTime() <= startedAt.UtcDateTime.AddSeconds(1);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }
}
