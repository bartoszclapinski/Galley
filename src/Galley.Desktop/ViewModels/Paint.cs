using Avalonia.Data.Converters;
using Avalonia.Media;

namespace Galley.Desktop.ViewModels;

/// <summary>Colours of the prototype that depend on state.</summary>
public static class Paint
{
    public static readonly IBrush Running = new SolidColorBrush(Color.Parse("#09672E"));
    public static readonly IBrush Waiting = new SolidColorBrush(Color.Parse("#A8372A"));

    /// <summary>Each agent's colour in the branch graph and on chips.</summary>
    public static readonly IValueConverter Agent = new FuncValueConverter<string, IBrush>(agent => agent switch
    {
        "cursor" => new SolidColorBrush(Color.Parse("#B88513")),
        _ => new SolidColorBrush(Color.Parse("#418AD1")),
    });

    private static readonly IBrush Dark = new SolidColorBrush(Color.Parse("#17191C"));
    private static readonly IBrush LightTrunk = new SolidColorBrush(Color.Parse("#D5D8DC"));
    private static readonly IBrush DarkTrunk = new SolidColorBrush(Color.Parse("#4A4E55"));

    /// <summary>The row background behind the branch head: dark when the row is expanded.</summary>
    public static readonly IValueConverter RowBackground = new FuncValueConverter<bool, IBrush>(expanded => expanded ? Dark : Avalonia.Media.Brushes.White);

    public static readonly IValueConverter Trunk = new FuncValueConverter<bool, IBrush>(expanded => expanded ? DarkTrunk : LightTrunk);

    /// <summary>Green for running, red for waiting on the owner.</summary>
    public static readonly IValueConverter RunningOrWaiting = new FuncValueConverter<bool, IBrush>(running => running ? Running : Waiting);
}
