using Avalonia;
using Avalonia.Controls;

namespace Galley.Desktop.Controls;

/// <summary>
/// A row that shows only the children that fit whole, in order; the rest are left out instead of being cut in half
/// (the limit bars of the top bar in a narrow window).
/// </summary>
public sealed class FitPanel : Panel
{
    public FitPanel() => ClipToBounds = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = 0, height = 0;
        var full = false;
        foreach (var child in Children)
        {
            child.Measure(Size.Infinity);
            if (!full && width + child.DesiredSize.Width <= availableSize.Width)
            {
                width += child.DesiredSize.Width;
                height = Math.Max(height, child.DesiredSize.Height);
            }
            else
            {
                full = true; // the ones after it stay out too, so the order never has holes
            }
        }

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        var full = false;
        foreach (var child in Children)
        {
            var size = child.DesiredSize;
            if (!full && x + size.Width <= finalSize.Width + 0.5)
            {
                child.Arrange(new Rect(x, 0, size.Width, finalSize.Height));
                x += size.Width;
            }
            else
            {
                full = true;
                child.Arrange(new Rect(-size.Width - 10_000, 0, size.Width, finalSize.Height)); // out of sight
            }
        }

        return finalSize;
    }
}
