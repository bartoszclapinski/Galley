namespace Galley.Core.Updates;

/// <summary>
/// The user's own PATH and the one entry Galley keeps on it (the folder with galley.exe). The installer asks
/// Galley itself to do this (<c>galley path add</c> / <c>remove</c>): the value is read and written in the registry
/// as it stands, so entries such as %USERPROFILE%\bin stay unexpanded, the value keeps its kind, and a long
/// PATH is never cut short.
/// </summary>
public static class UserPath
{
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

    /// <summary>Adds the folder to the current user's PATH or removes it. Returns what was done, in a sentence.</summary>
    public static string Set(string folder, bool present)
    {
        if (!OperatingSystem.IsWindows())
        {
            return "Nothing to do: the PATH is managed this way only on Windows.";
        }

        using var environment = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", writable: true)
            ?? throw new InvalidOperationException("The user's environment could not be opened.");
        var current = environment.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var kind = environment.GetValue("Path") is null ? Microsoft.Win32.RegistryValueKind.ExpandString : environment.GetValueKind("Path");
        var changed = WithEntry(current, folder, present);
        if (changed == current)
        {
            return present ? $"{folder} is already on your PATH." : $"{folder} was not on your PATH.";
        }

        environment.SetValue("Path", changed, kind);
        Announce();
        return present ? $"Added {folder} to your PATH (open a new terminal)." : $"Removed {folder} from your PATH.";
    }

    /// <summary>Tells running programs (Explorer, so new terminals) that the environment changed.</summary>
    private static void Announce()
    {
        try
        {
            SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, IntPtr.Zero, "Environment", 0x0002, 2000, out _);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // a new login picks it up anyway
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
}
