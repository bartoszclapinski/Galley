using Velopack;
using Velopack.Sources;

namespace Galley.Desktop.Services;

/// <summary>
/// The installed app (Velopack): what happens on install and uninstall, and updates from GitHub Releases.
/// Started from a build folder (dotnet run, the plain zip) none of this applies and nothing is checked.
/// </summary>
public static class AppUpdates
{
    public const string RepositoryUrl = "https://github.com/bartoszclapinski/Galley";

    /// <summary>
    /// What the app does when the installer starts it briefly (install, update, uninstall). Main must call
    /// Run() on this before anything else.
    /// </summary>
    public static VelopackApp Installer()
    {
        var app = VelopackApp.Build();
        if (OperatingSystem.IsWindows())
        {
            app.OnAfterInstallFastCallback(_ => SetOnPath(true)).OnBeforeUninstallFastCallback(_ => SetOnPath(false));
        }

        return app;
    }

    public static string CurrentVersion
    {
        get
        {
            var built = (typeof(AppUpdates).Assembly.GetName().Version?.ToString(3) ?? "dev") + " (not installed)";
            try
            {
                var manager = Manager();
                return manager.IsInstalled && manager.CurrentVersion is { } version ? version.ToString() : built;
            }
            catch (Exception)
            {
                return built; // the app must start whatever the updater thinks of this copy
            }
        }
    }

    /// <summary>Downloads a newer release if there is one; returns its version, or null. Never throws: no network is not an error.</summary>
    public static async Task<(string Version, Action InstallAndRestart)?> DownloadNewerAsync()
    {
        try
        {
            var manager = Manager();
            if (!manager.IsInstalled || await manager.CheckForUpdatesAsync() is not { } update)
            {
                return null;
            }

            await manager.DownloadUpdatesAsync(update);
            return (update.TargetFullRelease.Version.ToString(), () => manager.ApplyUpdatesAndRestart(update));
        }
        catch (Exception)
        {
            return null; // offline, rate-limited, no releases yet
        }
    }

    /// <summary>A PATH value with <paramref name="folder"/> added once at the end, or taken out; every other entry is kept as written.</summary>
    public static string WithEntry(string path, string folder, bool present)
    {
        folder = folder.TrimEnd('\\', '/');
        var entries = path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(e => !string.Equals(e.Trim().TrimEnd('\\', '/'), folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (present)
        {
            entries.Add(folder);
        }

        return string.Join(';', entries);
    }

    private static UpdateManager Manager() => new(new GithubSource(RepositoryUrl, null, prerelease: false));

    /// <summary>
    /// Puts the app's folder (it holds galley.exe, the command line) on the user's PATH, or takes it off.
    /// Only the user's own PATH is touched, and only this one entry: the value is read and written in the
    /// registry as it stands, so entries such as %USERPROFILE%\bin stay unexpanded and the value keeps its kind.
    /// </summary>
    private static void SetOnPath(bool present)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var environment = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (environment is null)
            {
                return;
            }

            var current = environment.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
            var kind = environment.GetValue("Path") is null ? Microsoft.Win32.RegistryValueKind.ExpandString : environment.GetValueKind("Path");
            environment.SetValue("Path", WithEntry(current, AppContext.BaseDirectory, present), kind);
        }
        catch (Exception)
        {
            // the installer must not fail over the PATH; galley.exe can still be started by its full path
        }
    }
}
