using System.Runtime.InteropServices;
using Galley.Core;

namespace Galley.Desktop.Services;

/// <summary>
/// The last resort for an error nothing else caught: it is written to a file in Galley's home, so it is not
/// lost with the window, and the app goes on where it can. Runs do not depend on the app, but the plan's
/// executor, delegated actions and the Assistant's wake-ups only work while it is open.
/// </summary>
public static class ErrorLog
{
    /// <summary>Where unexpected errors are written.</summary>
    public static string Path => System.IO.Path.Combine(GalleyPaths.Home, "errors.log");

    /// <summary>Appends the error to the file. Never throws: this is called where nothing else can be done.</summary>
    public static void Write(string where, Exception? error)
    {
        try
        {
            Directory.CreateDirectory(GalleyPaths.Home);
            File.AppendAllText(Path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {where}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // the home itself is out of reach; the message on screen is all there is
        }
    }

    /// <summary>One line for the owner about an error that was not expected.</summary>
    public static string Line(Exception error) =>
        $"Galley hit an unexpected error ({error.GetType().Name}: {error.Message}). The details are in {Path}. The app goes on; if something looks wrong, restart it.";

    /// <summary>Says why Galley cannot start, in a plain window: there is no app window yet to say it in.</summary>
    public static void ShowStartupFailure(Exception error)
    {
        Write("start-up", error);
        if (OperatingSystem.IsWindows())
        {
            MessageBoxW(IntPtr.Zero,
                $"Galley could not start.\n\n{error.GetType().Name}: {error.Message}\n\nGalley's home: {GalleyPaths.Home}\n(set by GALLEY_HOME; it must be a folder that can be reached and written to)\n\nDetails: {Path}",
                "Galley", 0x10);
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
