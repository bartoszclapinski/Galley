using Avalonia;
using Avalonia.Controls;

namespace Galley.Desktop.Controls;

/// <summary>
/// Lets a grid take its columns from a bound string ("64,*,140,0,…"), so the header and every row of a table
/// follow the widths the owner chose. A column of width 0 is hidden: the cells are clipped to their column.
/// </summary>
public sealed class GridColumns
{
    private GridColumns()
    {
    }

    public static readonly AttachedProperty<string?> LayoutProperty =
        AvaloniaProperty.RegisterAttached<GridColumns, Grid, string?>("Layout");

    static GridColumns() => LayoutProperty.Changed.AddClassHandler<Grid>((grid, e) =>
    {
        if (e.NewValue is not string { Length: > 0 } layout)
        {
            return;
        }

        grid.ColumnDefinitions = ColumnDefinitions.Parse(layout);
        Clip(grid);
        if (e.OldValue is null)
        {
            grid.AttachedToVisualTree += (_, _) => Clip(grid); // the cells are added after the grid's own attributes
        }
    });

    public static string? GetLayout(Grid grid) => grid.GetValue(LayoutProperty);

    public static void SetLayout(Grid grid, string? value) => grid.SetValue(LayoutProperty, value);

    private static void Clip(Grid grid)
    {
        foreach (var cell in grid.Children)
        {
            cell.ClipToBounds = true;
        }
    }
}
