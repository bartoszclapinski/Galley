using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Galley.Desktop.ViewModels;

/// <summary>One line of the tree of changed files: a directory (no file) or a file in it.</summary>
public sealed record ChangeTreeRow(string Label, int Depth, FileChangeViewModel? File)
{
    public bool IsDirectory => File is null;
    public bool IsFile => File is not null;
    public Avalonia.Thickness Indent => new(Depth * 14, 0, 0, 0);
    public string Stats => File?.Stats ?? "";

    /// <summary>The whole path, for the tooltip of a file whose name alone is shown.</summary>
    public string? Path => File?.Path;
}

/// <summary>Changed files as a tree: directories first, a chain of directories with nothing else in them on one line.</summary>
public static class ChangeTree
{
    private sealed class Node
    {
        public SortedDictionary<string, Node> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Name, FileChangeViewModel File)> Files { get; } = [];
    }

    public static IReadOnlyList<ChangeTreeRow> Build(IEnumerable<FileChangeViewModel> files)
    {
        var root = new Node();
        foreach (var file in files)
        {
            var parts = file.Path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            var node = root;
            foreach (var directory in parts[..^1])
            {
                node = node.Directories.TryGetValue(directory, out var next) ? next : node.Directories[directory] = new Node();
            }

            node.Files.Add((parts[^1], file));
        }

        var rows = new List<ChangeTreeRow>();
        Emit(root, 0, rows);
        return rows;
    }

    private static void Emit(Node node, int depth, List<ChangeTreeRow> rows)
    {
        foreach (var (name, child) in node.Directories)
        {
            var (label, at) = (name, child);
            while (at.Files.Count == 0 && at.Directories.Count == 1)
            {
                var only = at.Directories.First();
                (label, at) = (label + "/" + only.Key, only.Value); // src/app/ui on one line, not three
            }

            rows.Add(new ChangeTreeRow(label + "/", depth, null));
            Emit(at, depth + 1, rows);
        }

        rows.AddRange(node.Files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => new ChangeTreeRow(f.Name, depth, f.File)));
    }
}

/// <summary>
/// Looking at the files themselves: the selected ticket's changes as a tree, and the project or a run's worktree
/// opened in the owner's editor or in the file manager. Galley shows what agents changed; reading and searching
/// code is the editor's job.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private readonly Action<string, string> _openWith;

    /// <summary>The selected ticket's changed files as a tree (directories and files, in display order).</summary>
    public ObservableCollection<ChangeTreeRow> ChangeRows { get; } = [];

    [ObservableProperty] public partial ChangeTreeRow? SelectedChangeRow { get; set; }

    partial void OnSelectedChangeRowChanged(ChangeTreeRow? value)
    {
        if (value?.File is { } file)
        {
            SelectedChange = file; // a directory line shows nothing new: the diff stays on the last file
        }
    }

    private void RebuildChangeRows()
    {
        ChangeRows.Clear();
        foreach (var row in ChangeTree.Build(Changes))
        {
            ChangeRows.Add(row);
        }

        SelectedChangeRow = ChangeRows.FirstOrDefault(r => r.File is not null && r.File == SelectedChange);
    }

    /// <summary>The owner's editor ("editor" in projects.json: a command or a full path); empty = find VS Code or Cursor.</summary>
    private string Editor => _config.Editor?.Trim() ?? "";

    /// <summary>Where the selected run worked: its worktree, which holds the files as that run left them.</summary>
    private string? RunWorktree => SelectedRun?.Summary.WorktreePath ?? Ticket?.LatestRun?.WorktreePath;

    [RelayCommand]
    private void OpenProjectInEditor() => Open(SelectedProject?.Path, inEditor: true, "the project");

    [RelayCommand]
    private void OpenProjectFolder() => Open(SelectedProject?.Path, inEditor: false, "the project");

    [RelayCommand]
    private void OpenWorktreeInEditor() => Open(RunWorktree, inEditor: true, "this run's worktree");

    [RelayCommand]
    private void OpenWorktreeFolder() => Open(RunWorktree, inEditor: false, "this run's worktree");

    private void Open(string? path, bool inEditor, string what)
    {
        if (path is null)
        {
            StatusText = $"There is no folder for {what}.";
            return;
        }

        try
        {
            if (inEditor)
            {
                _openWith(Editor, path);
            }
            else
            {
                _openUrl(path);
            }

            StatusText = inEditor ? $"Opened {path} in the editor." : $"Opened {path}.";
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            StatusText = e is InvalidOperationException
                ? e.Message
                : inEditor ? $"Could not start the editor ({e.Message}). Set \"editor\" in projects.json to your editor's command or full path."
                : $"Could not open {path}: {e.Message}";
        }
    }

    /// <summary>Starts the editor on a folder. A folder that is gone (a cleaned up worktree) is said plainly, not opened empty.</summary>
    private static void StartEditor(string editor, string path)
    {
        if (!Directory.Exists(path))
        {
            throw new InvalidOperationException($"{path} is not there any more (the worktree was cleaned up; its branch is still in the repository).");
        }

        var program = Galley.Desktop.Services.EditorFinder.Find(editor)
            ?? throw new InvalidOperationException(editor.Length > 0
                ? $"The editor \"{editor}\" (\"editor\" in projects.json) was not found: give its full path, e.g. D:/Programs/cursor/Cursor.exe."
                : "No editor found (looked for VS Code and Cursor). Set \"editor\" in projects.json to your editor's full path.");

        // A launcher script (code.cmd) goes through the shell, hidden, so it shows no console window; a program is started directly.
        var script = program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var start = script
            ? new System.Diagnostics.ProcessStartInfo(program) { UseShellExecute = true, Arguments = $"\"{path}\"", WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden }
            : new System.Diagnostics.ProcessStartInfo(program) { UseShellExecute = false, ArgumentList = { path } };
        System.Diagnostics.Process.Start(start);
    }
}
