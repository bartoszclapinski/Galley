using System.ComponentModel;
using System.Diagnostics;

namespace Galley.Core.Runs;

/// <summary>Checks whether the Galley process that started a run is still alive.</summary>
public static class HostProcess
{
    public static bool IsAlive(RunSummary run)
    {
        if (run.HostProcessId is not { } pid)
        {
            return true; // older runs did not record their host; do not guess
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            // A process started after the run cannot be its host: the id was reused.
            return !process.HasExited && process.StartTime.ToUniversalTime() <= run.StartedAt.UtcDateTime.AddSeconds(1);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }
}
