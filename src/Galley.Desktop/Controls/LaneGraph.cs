using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Galley.Desktop.Controls;

/// <summary>
/// The branch graph of a run in the Runs table (prototype: "branch from main … now"): the base branch as a thin
/// line, the run's branch forking off when it started and its head where it is now (or where it finished).
/// </summary>
public sealed class LaneGraph : Control
{
    public static readonly StyledProperty<double> StartProperty = AvaloniaProperty.Register<LaneGraph, double>(nameof(Start));
    public static readonly StyledProperty<double> EndProperty = AvaloniaProperty.Register<LaneGraph, double>(nameof(End), 1);
    public static readonly StyledProperty<IBrush?> LaneProperty = AvaloniaProperty.Register<LaneGraph, IBrush?>(nameof(Lane), Brushes.Gray);
    public static readonly StyledProperty<IBrush?> TrunkProperty = AvaloniaProperty.Register<LaneGraph, IBrush?>(nameof(Trunk), new SolidColorBrush(Color.Parse("#D5D8DC")));
    public static readonly StyledProperty<IBrush?> HoleProperty = AvaloniaProperty.Register<LaneGraph, IBrush?>(nameof(Hole), Brushes.White);
    public static readonly StyledProperty<bool> LiveProperty = AvaloniaProperty.Register<LaneGraph, bool>(nameof(Live));

    static LaneGraph() => AffectsRender<LaneGraph>(StartProperty, EndProperty, LaneProperty, TrunkProperty, HoleProperty, LiveProperty);

    public double Start { get => GetValue(StartProperty); set => SetValue(StartProperty, value); }
    public double End { get => GetValue(EndProperty); set => SetValue(EndProperty, value); }
    public IBrush? Lane { get => GetValue(LaneProperty); set => SetValue(LaneProperty, value); }
    public IBrush? Trunk { get => GetValue(TrunkProperty); set => SetValue(TrunkProperty, value); }

    /// <summary>The row's background, so the head looks like a ring.</summary>
    public IBrush? Hole { get => GetValue(HoleProperty); set => SetValue(HoleProperty, value); }

    public bool Live { get => GetValue(LiveProperty); set => SetValue(LiveProperty, value); }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width - 8;
        if (width <= 0)
        {
            return;
        }

        var trunkY = 8.5;
        var laneY = 22;
        var x0 = 1 + Start * width;
        var x1 = Math.Max(x0 + 8, End * width);
        var lane = new Pen(Lane, 2);

        context.DrawLine(new Pen(Trunk, 1), new Point(0, trunkY), new Point(Bounds.Width, trunkY));
        context.DrawLine(lane, new Point(x0, trunkY), new Point(x0, laneY));
        context.DrawLine(lane, new Point(x0, laneY), new Point(x1 - 6, laneY));
        context.DrawEllipse(Lane, null, new Point((x0 + x1) / 2, laneY), 4, 4);
        context.DrawEllipse(Hole, new Pen(Lane, 2), new Point(x1, laneY), Live ? 6 : 5, Live ? 6 : 5);
    }
}
