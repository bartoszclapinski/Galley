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
    public static async Task<(string Version, Action InstallAndRestart)?> DownloadNewerAsync()
    {
        try
        {
            if (InstalledFolder is not { } folder
                || await Core.Updates.AppUpdates.DownloadNewerAsync(Http, BuiltVersion, Path.Combine(Path.GetTempPath(), "Galley-update")) is not var (release, installer))
            {
                return null;
            }

            return (release.Version, () => InstallAndRestart(installer, folder));
        }
        catch (Exception e) when (e is HttpRequestException or IOException or TaskCanceledException or UnauthorizedAccessException)
        {
            return null; // offline, rate-limited, no releases yet
        }
    }

    /// <summary>
    /// Starts the installer without windows, into the folder Galley is in, and closes the app; the installer
    /// waits for it to be gone and starts Galley again afterwards.
    /// </summary>
    private static void InstallAndRestart(string installer, string folder)
    {
        // NSIS wants /D last and unquoted, even when the path has spaces.
        Process.Start(new ProcessStartInfo(installer, $"/S /RELAUNCH /D={folder}") { UseShellExecute = false });
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime app)
        {
            app.Shutdown();
        }
        else
        {
            Environment.Exit(0);
        }
    }
}
