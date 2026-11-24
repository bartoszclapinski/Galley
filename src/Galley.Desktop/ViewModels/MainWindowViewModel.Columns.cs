using System.Globalization;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Galley.Core.Projects;

namespace Galley.Desktop.ViewModels;

/// <summary>The Runs table's columns: the owner drags their widths and hides the ones he does not need; remembered in projects.json.</summary>
public sealed partial class MainWindowViewModel
{
    public const int ColumnMax = 600;

    /// <summary>The columns right of the title, in order. Ticket and Title always stay.</summary>
    private static readonly (string Name, string Title, int Width, int Min)[] ColumnSpecs =
    [
        ("agent", "Agent", 140, 60),
        ("state", "State", 130, 60),
        ("lane", "Branch graph", 210, 80),
        ("time", "Time", 58, 40),
        ("cost", "Cost", 54, 40),
        ("tests", "Tests", 66, 40),
        ("intent", "Intent", 48, 40),
    ];

    /// <summary>Width per column; 0 = hidden.</summary>
    private readonly Dictionary<string, int> _columns = ColumnSpecs.ToDictionary(c => c.Name, c => c.Width);

    private bool _columnsLoaded;

    /// <summary>The column widths of the table's header and rows, as a grid understands them.</summary>
    public string RunsColumns => "64,*," + string.Join(",", ColumnSpecs.Select(c => _columns[c.Name].ToString(CultureInfo.InvariantCulture)));

    /// <summary>The header's menu: a line per column to show or hide it, and a way back to the defaults.</summary>
    public IReadOnlyList<ColumnChoice> ColumnChoices =>
    [
        .. ColumnSpecs.Select(c => new ColumnChoice((_columns[c.Name] > 0 ? "✓  " : "     ") + c.Title, ToggleColumnCommand, c.Name)),
        new ColumnChoice("Reset columns", ResetColumnsCommand, null),
    ];

    /// <summary>Dragging a column's left edge: wider to the left, within sensible limits.</summary>
    public void ResizeColumn(string name, double delta)
    {
        if (ColumnSpecs.FirstOrDefault(c => c.Name == name) is { Name: not null } spec && _columns[name] > 0)
        {
            _columns[name] = (int)Math.Clamp(Math.Round(_columns[name] - delta), spec.Min, ColumnMax);
            OnPropertyChanged(nameof(RunsColumns));
        }
    }

    [RelayCommand]
    private async Task ToggleColumn(string? name)
    {
        if (ColumnSpecs.FirstOrDefault(c => c.Name == name) is { Name: not null } spec)
        {
            _columns[spec.Name] = _columns[spec.Name] > 0 ? 0 : spec.Width;
            await ColumnsChangedAsync();
        }
    }

    [RelayCommand]
    private async Task ResetColumns()
    {
        foreach (var spec in ColumnSpecs)
        {
            _columns[spec.Name] = spec.Width;
        }

        await ColumnsChangedAsync();
    }

    private async Task ColumnsChangedAsync()
    {
        OnPropertyChanged(nameof(RunsColumns));
        OnPropertyChanged(nameof(ColumnChoices));
        await SaveColumnsAsync();
    }

    /// <summary>A drag ended or a column was shown or hidden: remember the columns.</summary>
    public async Task SaveColumnsAsync()
    {
        try
        {
            var config = await GalleyConfig.LoadAsync(_configPath);
            config = config with { RunsColumns = ColumnSpecs.All(c => _columns[c.Name] == c.Width) ? null : new Dictionary<string, int>(_columns) };
            await config.SaveAsync(_configPath);
            _config = config;
        }
        catch (IOException)
        {
            // the columns are a convenience; they stay as set for this session
        }
    }

    /// <summary>Takes the remembered columns once, when the settings are first read.</summary>
    private void LoadColumns()
    {
        if (!_columnsLoaded && _config.RunsColumns is { } saved)
        {
            foreach (var spec in ColumnSpecs)
            {
                if (saved.TryGetValue(spec.Name, out var width))
                {
                    _columns[spec.Name] = width <= 0 ? 0 : Math.Clamp(width, spec.Min, ColumnMax);
                }
            }

            OnPropertyChanged(nameof(RunsColumns));
            OnPropertyChanged(nameof(ColumnChoices));
        }

        _columnsLoaded = true;
    }
}

/// <summary>One line of the table header's menu.</summary>
public sealed record ColumnChoice(string Text, ICommand Command, string? Parameter);
