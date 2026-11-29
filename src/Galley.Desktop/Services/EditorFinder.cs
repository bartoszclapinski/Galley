namespace Galley.Desktop.Services;

/// <summary>
/// Finds the program that opens a folder in the owner's editor. Named in projects.json ("editor"): that command or
/// path. Not named: VS Code or Cursor, on PATH, in their usual install places, or wherever one of them is running
/// from now (an editor installed on another drive is on no list, but it is usually open).
/// </summary>
public static class EditorFinder
{
    private static readonly string[] Extensions = ["", ".exe", ".cmd", ".bat", ".com"];
    private static readonly string[] Known = ["code", "cursor"];

    public static string? Find(string? configured) => Find(
        configured,
        File.Exists,
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        UsualPlaces(),
        Running);

    /// <param name="usualPlaces">Full paths to try when nothing is on PATH.</param>
    /// <param name="running">Paths of editors that are running now, asked for last.</param>
    public static string? Find(string? configured, Func<string, bool> exists, IReadOnlyList<string> pathDirectories, IReadOnlyList<string> usualPlaces, Func<IEnumerable<string>> running)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var named = configured.Trim().Trim('"');
            return named.Contains(Path.DirectorySeparatorChar) || named.Contains('/') || Path.IsPathRooted(named)
                ? Extensions.Select(e => named + e).FirstOrDefault(exists)
                : OnPath(named, exists, pathDirectories);
        }

        return Known.Select(name => OnPath(name, exists, pathDirectories)).FirstOrDefault(p => p is not null)
            ?? usualPlaces.FirstOrDefault(exists)
            ?? running().FirstOrDefault(exists);
    }

    private static string? OnPath(string name, Func<string, bool> exists, IReadOnlyList<string> directories) =>
        directories.SelectMany(d => Extensions.Skip(Path.HasExtension(name) ? 0 : 1).Select(e => Path.Combine(d, Path.HasExtension(name) ? name : name + e))).FirstOrDefault(exists);

    private static string[] UsualPlaces()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return
        [
            Path.Combine(local, "Programs", "Microsoft VS Code", "Code.exe"),
            Path.Combine(programs, "Microsoft VS Code", "Code.exe"),
            Path.Combine(local, "Programs", "cursor", "Cursor.exe"),
            Path.Combine(programs, "cursor", "Cursor.exe"),
        ];
    }

    private static IEnumerable<string> Running()
    {
        foreach (var name in (string[])["Code", "Cursor"])
        {
            foreach (var process in System.Diagnostics.Process.GetProcessesByName(name))
            {
                string? path = null;
                try
                {
                    path = process.MainModule?.FileName;
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // a process of another user, or one that just ended: not ours to ask
                }

                if (path is not null)
                {
                    yield return path;
                }
            }
        }
    }
}
