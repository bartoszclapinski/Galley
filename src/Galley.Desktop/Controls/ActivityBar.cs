using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Galley.Desktop.ViewModels;

namespace Galley.Desktop.Controls;

/// <summary>Where a run's time went (concept 3b, under the steps): one segment per step, as wide as it took.</summary>
public sealed class ActivityBar : Control
{
    public static readonly StyledProperty<IReadOnlyList<(StepKind Kind, double Seconds)>?> ItemsProperty =
        AvaloniaProperty.Register<ActivityBar, IReadOnlyList<(StepKind Kind, double Seconds)>?>(nameof(Items));

    static ActivityBar() => AffectsRender<ActivityBar>(ItemsProperty);

    public IReadOnlyList<(StepKind Kind, double Seconds)>? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }

    public static IBrush BrushOf(StepKind kind) => kind switch
    {
        StepKind.Plan or StepKind.Says => Plan,
        StepKind.Read => Read,
        StepKind.Edit => Edit,
        StepKind.Run => Run,
        StepKind.Error => Error,
        _ => Other,
    };

    private static readonly IBrush Plan = new ImmutableSolidColorBrush(Color.Parse("#D9C6E8"));
    private static readonly IBrush Read = new ImmutableSolidColorBrush(Color.Parse("#BCD5F1"));
    private static readonly IBrush Edit = new ImmutableSolidColorBrush(Color.Parse("#BDE3C6"));
    private static readonly IBrush Run = new ImmutableSolidColorBrush(Color.Parse("#F1D9A2"));
    private static readonly IBrush Error = new ImmutableSolidColorBrush(Color.Parse("#F4C3BC"));
    private static readonly IBrush Other = new ImmutableSolidColorBrush(Color.Parse("#E4E6E9"));

    public override void Render(DrawingContext context)
    {
        if (Items is not { Count: > 0 } items)
        {
            return;
        }

        // With many steps there is no room for gaps and minimum widths: the segments then share the width as they are.
        var roomy = Bounds.Width - 2.0 * (items.Count - 1) >= items.Count;
        var gap = roomy ? 2.0 : 0;
        var total = items.Sum(i => i.Seconds);
        var width = Bounds.Width - gap * (items.Count - 1);
        var x = 0.0;
        using var clip = context.PushClip(new Rect(Bounds.Size));
        foreach (var (kind, seconds) in items)
        {
            var w = total <= 0 ? width / items.Count : width * seconds / total;
            w = roomy ? Math.Max(1, w) : w;
            context.FillRectangle(BrushOf(kind), new Rect(x, 0, w, Bounds.Height));
            x += w + gap;
        }
    }
}
