using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Galley.Desktop.ViewModels;

/// <summary>
/// App updates: a newer release is downloaded in the background and offered in the status bar. It is installed
/// only on the owner's click, and never while agents are working: their host processes run from the app's folder.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

    private DateTimeOffset _lastUpdateCheck = DateTimeOffset.MinValue;
    private Func<Task<string?>>? _installUpdate;

    /// <summary>
    /// Looks for a newer release and downloads it (set by the app; tests leave it out). What it returns installs
    /// the release and closes the app, or says why it could not.
    /// </summary>
    public Func<Task<(string Version, Func<Task<string?>> InstallAndRestart)?>>? DownloadNewerVersion { get; set; }

    /// <summary>The running version, for the status bar.</summary>
    public string AppVersion { get; init; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdate), nameof(UpdateText))]
    public partial string UpdateVersion { get; set; } = "";

    public bool HasUpdate => UpdateVersion.Length > 0;

    public string UpdateText => !HasUpdate ? ""
        : SomethingIsWorking ? $"Galley {UpdateVersion} is ready; it can be installed when no agent is working"
        : $"Install Galley {UpdateVersion} and restart";

    public bool CanInstallUpdate => HasUpdate && !SomethingIsWorking;

    /// <summary>Runs, a retro or the Assistant: each is a galley.exe process running from the app's folder.</summary>
    private bool SomethingIsWorking => AgentsWorking > 0 || IsAssistantThinking
        || _retros.Retros.Any(r => r.IsRunning && _isProcessAlive(r.Started.HostProcessId, r.Started.OccurredAt));

    [RelayCommand]
    private async Task InstallUpdate()
    {
        if (!CanInstallUpdate || _installUpdate is not { } install)
        {
            return;
        }

        if (await install() is { } refusal)
        {
            // Said where it is seen; the release is looked for again, which also fetches a missing installer.
            ActionError = refusal;
            StatusText = refusal;
            UpdateVersion = "";
            _installUpdate = null;
            _lastUpdateCheck = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Something that went wrong outside an action of the owner's (adding a project, a paste, an update): shown like a failed action.</summary>
    public void ReportProblem(string message)
    {
        ActionError = message;
        StatusText = message;
    }

    private async Task CheckForUpdateAsync()
    {
        if (DownloadNewerVersion is null || HasUpdate || _now() - _lastUpdateCheck < UpdateCheckInterval)
        {
            return;
        }

        _lastUpdateCheck = _now();
        if (await DownloadNewerVersion() is { } newer)
        {
            _installUpdate = newer.InstallAndRestart;
            UpdateVersion = newer.Version;
        }
    }

    private void NotifyUpdate()
    {
        OnPropertyChanged(nameof(UpdateText));
        OnPropertyChanged(nameof(CanInstallUpdate));
    }
}
