using System.Diagnostics;
using Galley.Core.Updates;

namespace Galley.Desktop.Services;

/// <summary>
/// The installed app and its updates. Galley is installed by its own installer (installer/galley.nsi), which
/// notes the folder in the user's registry; a copy started from anywhere else (a build folder, the plain zip)
/// is "not installed" and never updates itself. An update is the next release's installer, downloaded from
/// GitHub, checked, and started on the owner's click into the same folder.
/// </summary>
public static class AppUpdates
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    private static string BuiltVersion => typeof(AppUpdates).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The folder the installer put Galley in, when this copy runs from it; otherwise null.</summary>
    public static string? InstalledFolder
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Galley");
                var here = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
                return key?.GetValue("InstallDir") is string folder
                    && string.Equals(Path.TrimEndingDirectorySeparator(folder), here, StringComparison.OrdinalIgnoreCase)
                        ? here
                        : null;
            }
            catch (Exception e) when (e is System.Security.SecurityException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>The running version, for the status bar.</summary>
    public static string CurrentVersion => InstalledFolder is null ? BuiltVersion + " (not installed)" : BuiltVersion;

    /// <summary>Downloads a newer release's installer if there is one; returns its version and how to install it. Never throws: no network is not an error.</summary>
    /// <remarks>
    /// The installer is kept in Galley's home (updates), not in the system's temp folder: that is where the owner
    /// chose to keep Galley's data, and only the installer of the next version is ever kept there.
    /// </remarks>
    public static async Task<(string Version, Func<Task<string?>> InstallAndRestart)?> DownloadNewerAsync()
    {
        try
        {
            if (InstalledFolder is not { } folder)
            {
                return null;
            }

            RemoveEarlierDownloads();
            if (await Core.Updates.AppUpdates.DownloadNewerAsync(Http, BuiltVersion, Path.Combine(Core.GalleyPaths.Home, "updates")) is not var (release, installer))
            {
                return null;
            }

            return (release.Version, () => InstallAndRestartAsync(installer, release, folder));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            return null; // offline, rate-limited, no releases yet
        }
    }

    /// <summary>Earlier versions kept the installer in the system's temp folder and never removed it.</summary>
    private static void RemoveEarlierDownloads()
    {
        try
        {
            var old = Path.Combine(Path.GetTempPath(), "Galley-update");
            if (Directory.Exists(old))
            {
                Directory.Delete(old, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // in use or not ours to remove: left alone
        }
    }

    /// <summary>
    /// Why the installer would refuse to replace the app's files right now, or null. It runs without windows, so
    /// what it would refuse is asked here first, where it can be said: a galley command running from the app's
    /// folder (an agent's host, a terminal, an MCP server), or a second Galley window.
    /// </summary>
    public static string? BusyReason(string folder)
    {
        var cli = Path.Combine(folder, "galley.exe");
        try
        {
            if (File.Exists(cli))
            {
                using var probe = new FileStream(cli, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite); // a running program's file cannot be opened for writing
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "A galley command is still running from Galley's folder (an agent, a galley command in a terminal, or an MCP server another tool started). "
                + "The update replaces that program: let it end or close it, then click again.";
        }

        try
        {
            using var me = Process.GetCurrentProcess();
            var others = Process.GetProcessesByName(me.ProcessName).Where(p => p.Id != me.Id).ToList();
            var same = others.Any(p =>
            {
                try
                {
                    return p.MainModule?.FileName is not { } file || file.StartsWith(folder, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    return true; // cannot tell: counted, rather than closing the app for an update that will not happen
                }
            });
            others.ForEach(p => p.Dispose());
            return same ? "Another Galley window is open. Close it, then click again." : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>What Galley says when the installer started it again without having installed anything.</summary>
    public static string? FailedUpdateNote(IEnumerable<string> arguments) =>
        arguments.FirstOrDefault(a => a.StartsWith("--update-failed", StringComparison.Ordinal)) is null
            ? null
            : "The update was not installed: a galley command was still running from Galley's folder (an agent, a terminal, an MCP server). "
                + "Nothing was changed. Let it end, then install the update again from the status bar.";

    /// <summary>
    /// Starts the installer without windows, into the folder Galley is in, and closes the app; the installer
    /// waits for it to be gone and starts Galley again afterwards. Returns why that was not done, when it was not.
    /// </summary>
    private static async Task<string?> InstallAndRestartAsync(string installer, AppRelease release, string folder)
    {
        if (BusyReason(folder) is { } busy)
        {
            return busy;
        }

        try
        {
            // Downloaded and checked earlier, perhaps days ago: it is checked again before it is run.
            if (!await Core.Updates.AppUpdates.IsIntactAsync(installer, release))
            {
                return "The downloaded installer is gone or was changed; it is downloaded again now and offered when it is ready.";
            }

            // NSIS wants /D last and unquoted, even when the path has spaces.
            using var started = Process.Start(new ProcessStartInfo(installer, $"/S /RELAUNCH /D={folder}") { UseShellExecute = false });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return "The installer could not be started: " + e.Message;
        }

        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime app)
        {
            app.Shutdown();
        }
        else
        {
            Environment.Exit(0);
        }

        return null;
    }
}
