namespace Galley.Core.Runs;

/// <summary>
/// One start at a time, across processes. The day's budget is checked when a run is asked for, but what a run
/// holds of it is only in the log once the run has started, seconds later. Two starts in that gap would both
/// see the same room and both take it. So a start holds this lock from its check until its runs are in the log
/// (or it gave up); the next start waits and then sees them.
/// It is a file held open in Galley's home: when its process ends for any reason, the lock is gone with it.
/// </summary>
public sealed class StartLock : IDisposable
{
    private FileStream? _file;

    private StartLock(FileStream file) => _file = file;

    /// <summary>Waits for the lock. Returns null when it could not be had in time: the start then goes on without it, rather than not at all.</summary>
    public static async Task<StartLock?> AcquireAsync(string home, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(home, "start.lock");
        var until = DateTimeOffset.UtcNow + wait;
        while (true)
        {
            try
            {
                Directory.CreateDirectory(home);
                return new StartLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (DateTimeOffset.UtcNow >= until)
                {
                    return null;
                }

                await Task.Delay(150, cancellationToken);
            }
        }
    }

    /// <summary>Lets the next start in. Safe to call more than once and from any thread.</summary>
    public void Dispose() => Interlocked.Exchange(ref _file, null)?.Dispose();
}
