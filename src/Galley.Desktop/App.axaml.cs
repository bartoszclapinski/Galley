using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Galley.Core;
using Galley.Core.Events;
using Galley.Desktop.ViewModels;

namespace Galley.Desktop;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // Opening the log only creates the schema if missing; it is quick enough to do synchronously.
            var eventLog = SqliteEventLog.OpenAsync(GalleyPaths.EventLog).GetAwaiter().GetResult();
            desktop.MainWindow = new MainWindow(new MainWindowViewModel(eventLog, GalleyPaths.EventLog, GalleyPaths.Config,
                voice: OperatingSystem.IsWindows() ? new Galley.Speech.WhisperVoice(Galley.Speech.WhisperVoice.DefaultModelPath(GalleyPaths.Home)) : null)
            {
                AppVersion = Services.AppUpdates.CurrentVersion,
                AgentSessionRecords = Galley.Cli.AgentFactory.SessionRecords,
                DownloadNewerVersion = Services.AppUpdates.DownloadNewerAsync,
                ListCursorModels = async () => await Galley.Agents.Cursor.CursorCli.ListModelsAsync(
                    (await Galley.Core.Projects.GalleyConfig.LoadAsync(GalleyPaths.Config)).CursorCli ?? "agent"),
            });

            if (Services.AppUpdates.FailedUpdateNote(desktop.Args ?? []) is { } notInstalled)
            {
                (desktop.MainWindow.DataContext as MainWindowViewModel)?.ReportProblem(notInstalled);
            }

            // The last resort: an error no command caught does not close the app. It is written down and said on
            // screen; the app goes on (a restart is advised in the message).
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Services.ErrorLog.Write("ui", e.Exception);
                (desktop.MainWindow?.DataContext as MainWindowViewModel)?.ReportUnexpected(Services.ErrorLog.Line(e.Exception));
                e.Handled = true;
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
