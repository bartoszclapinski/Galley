using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Galley.Desktop.Controls;

/// <summary>
/// The Workflow screen's activity diagram with swimlanes (prototype: flowSvg, 1500×460, five lanes of 92 px).
/// Drawn in the prototype's own coordinates and scaled to the width when <see cref="Fit"/> is on.
/// Clicking a step selects its stage.
/// </summary>
public sealed class FlowDiagram : Control
{
    private const double W = 1500, H = 460, Lane = 92;

    public static readonly StyledProperty<string?> SelectedStageProperty = AvaloniaProperty.Register<FlowDiagram, string?>(nameof(SelectedStage));
    public static readonly StyledProperty<int> RunningProperty = AvaloniaProperty.Register<FlowDiagram, int>(nameof(Running));
    public static readonly StyledProperty<int> NeedsYouProperty = AvaloniaProperty.Register<FlowDiagram, int>(nameof(NeedsYou));
    public static readonly StyledProperty<int> ProposalsProperty = AvaloniaProperty.Register<FlowDiagram, int>(nameof(Proposals));
    public static readonly StyledProperty<bool> FitProperty = AvaloniaProperty.Register<FlowDiagram, bool>(nameof(Fit), true);
    public static readonly StyledProperty<ICommand?> CommandProperty = AvaloniaProperty.Register<FlowDiagram, ICommand?>(nameof(Command));

    static FlowDiagram()
    {
        AffectsRender<FlowDiagram>(SelectedStageProperty, RunningProperty, NeedsYouProperty, ProposalsProperty);
        AffectsMeasure<FlowDiagram>(FitProperty);
    }

    public string? SelectedStage { get => GetValue(SelectedStageProperty); set => SetValue(SelectedStageProperty, value); }
    public int Running { get => GetValue(RunningProperty); set => SetValue(RunningProperty, value); }
    public int NeedsYou { get => GetValue(NeedsYouProperty); set => SetValue(NeedsYouProperty, value); }
    public int Proposals { get => GetValue(ProposalsProperty); set => SetValue(ProposalsProperty, value); }
    public bool Fit { get => GetValue(FitProperty); set => SetValue(FitProperty, value); }
    public ICommand? Command { get => GetValue(CommandProperty); set => SetValue(CommandProperty, value); }

    private static readonly string[] LaneNames = ["You", "Assistant", "Agents", "Reviewer", "Galley · auto"];
    private static readonly IBrush[] LaneColors = [Hex("#17191C"), Hex("#D15D4D"), Hex("#418AD1"), Hex("#C8942D"), Hex("#9AA0A8")];

    private static readonly IBrush Ink = Hex("#17191C"), Muted = Hex("#6B7078"), Edge = Hex("#454A52"), Line = Hex("#E4E6E9"),
        Alt = Hex("#FAFBFC"), SelectedFill = Hex("#E8F3FF"), Badge = Hex("#CB4838");

    private sealed record Node(string Stage, int Lane, double X, string Title, string Sub, bool Dashed = false, Func<FlowDiagram, int>? Count = null);

    private static readonly Node[] Nodes =
    [
        new("plan", 1, 250, "Draft ticket", "from your words or voice"),
        new("plan", 0, 370, "Approve intent", "checkable lines"),
        new("assign", 1, 490, "Suggest agent", "asks to start"),
        new("assign", 0, 610, "Start run", "pick agent · model"),
        new("run", 2, 750, "Run in worktree", "parallel, isolated", Count: d => d.Running),
        new("run", 0, 780, "Redirect or stop", "through the Assistant", Dashed: true),
        new("self", 2, 880, "Self-check", "each intent line"),
        new("review", 4, 1000, "Check", "the project's command"),
        new("review", 3, 1000, "Review vs intent", "other model, read-only"),
        new("merge", 1, 1240, "Order merges", "overlaps first"),
        new("merge", 4, 1240, "Merge PR", "your click or your rule"),
        new("retro", 2, 1400, "Retro", "proposes with evidence"),
        new("retro", 0, 1400, "Approve change", "with evidence", Count: d => d.Proposals),
    ];

    private sealed record EdgeDef(string Path, bool Dashed = false, string? Label = null, double LabelX = 0, double LabelY = 0);

    private static readonly EdgeDef[] Edges =
    [
        new("M178 46 H250 V114"), new("M308 138 H370 V70"), new("M428 46 H490 V114"), new("M548 138 H610 V70"), new("M668 46 H700 V206"),
        new("M765 206 V70", true, "watch", 714, 150), new("M795 70 V206", true, "redirect", 802, 150),
        new("M808 230 H820"), new("M880 252 V414 H940"), new("M1000 392 V346"), new("M1058 322 H1090 V50"),
        new("M1150 46 H1240 V114", false, "open PR", 1162, 38), new("M1120 76 V268 H780 V254", true, "send back with a note", 950, 262),
        new("M1120 16 V8 H1170", false, "drop", 1190, 12),
        new("M1240 160 V390"), new("M1298 414 H1400 V254", true, "after merge", 1308, 406), new("M1400 208 V70"),
        new("M1458 46 H1482 V452 H720 V254", true, "approved changes apply to the next runs", 880, 446),
    ];

    private double Scale => Fit && Bounds.Width > 0 ? Bounds.Width / W : 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Fit && double.IsFinite(availableSize.Width) && availableSize.Width > 0)
        {
            return new Size(availableSize.Width, availableSize.Width * H / W);
        }

        return new Size(W, H);
    }

    public override void Render(DrawingContext context)
    {
        using var _ = context.PushTransform(Matrix.CreateScale(Scale, Scale));
        var font = TextElement.GetFontFamily(this);

        for (var i = 0; i < LaneNames.Length; i++)
        {
            var y = i * Lane;
            context.FillRectangle(i % 2 == 1 ? Alt : Brushes.White, new Rect(0, y, W, Lane));
            context.DrawLine(new Pen(Line, 1), new Point(0, y + Lane), new Point(W, y + Lane));
            context.FillRectangle(LaneColors[i], new Rect(14, y + 41, 9, 9), 2);
            Text(context, font, LaneNames[i], 30, y + 50, 12, FontWeight.Bold, Ink, TextAlignment.Left);
        }

        context.DrawLine(new Pen(Line, 1), new Point(132, 0), new Point(132, H));

        foreach (var edge in Edges)
        {
            DrawEdge(context, edge);
            if (edge.Label is { } label)
            {
                Text(context, font, label, edge.LabelX, edge.LabelY, 10.5, FontWeight.Normal, Muted, TextAlignment.Left);
            }
        }

        context.DrawEllipse(Ink, null, new Point(170, 46), 8, 8);
        context.DrawEllipse(Brushes.White, new Pen(Ink, 1.4), new Point(1178, 8), 6, 6);
        context.DrawEllipse(Ink, null, new Point(1178, 8), 3, 3);

        foreach (var node in Nodes)
        {
            var cy = node.Lane * Lane + 46;
            var selected = node.Stage == SelectedStage;
            var pen = new Pen(selected ? Ink : LaneColors[node.Lane], selected ? 2.4 : 1.5, node.Dashed ? new DashStyle([4 / 1.5, 3 / 1.5], 0) : null);
            context.DrawRectangle(selected ? SelectedFill : Brushes.White, pen, new Rect(node.X - 58, cy - 22, 116, 44), 8, 8);
            Text(context, font, node.Title, node.X, cy - 2, 12, FontWeight.SemiBold, Ink, TextAlignment.Center);
            Text(context, font, node.Sub, node.X, cy + 13, 10, FontWeight.Normal, Muted, TextAlignment.Center);
            if (node.Count?.Invoke(this) is > 0 and var count)
            {
                DrawBadge(context, font, node.X + 56, cy - 22, count, node.Lane == 0 ? Badge : Ink);
            }
        }

        var decide = SelectedStage == "decide";
        var diamond = new PolylineGeometry([new Point(1120, 14), new Point(1152, 46), new Point(1120, 78), new Point(1088, 46)], true);
        context.DrawGeometry(decide ? SelectedFill : Brushes.White, new Pen(Ink, decide ? 2.4 : 1.6), diamond);
        Text(context, font, "Verdict", 1120, 44, 11, FontWeight.Bold, Ink, TextAlignment.Center);
        Text(context, font, "you", 1120, 57, 9.5, FontWeight.Normal, Muted, TextAlignment.Center);
        if (NeedsYou > 0)
        {
            DrawBadge(context, font, 1150, 18, NeedsYou, Badge);
        }
    }

    private static void DrawBadge(DrawingContext context, FontFamily font, double cx, double cy, int count, IBrush fill)
    {
        context.DrawEllipse(fill, null, new Point(cx, cy), 10, 10);
        Text(context, font, count.ToString(CultureInfo.InvariantCulture), cx, cy + 4, 11, FontWeight.Bold, Brushes.White, TextAlignment.Center);
    }

    private static void DrawEdge(DrawingContext context, EdgeDef edge)
    {
        var points = ParsePath(edge.Path);
        var pen = new Pen(Edge, 1.4, edge.Dashed ? new DashStyle([5 / 1.4, 4 / 1.4], 0) : null);
        var end = points[^1];
        var before = points[^2];
        var length = Math.Sqrt(Math.Pow(end.X - before.X, 2) + Math.Pow(end.Y - before.Y, 2));
        var (ux, uy) = ((end.X - before.X) / length, (end.Y - before.Y) / length);

        // The prototype's marker: a 10-unit triangle at 7×stroke width, with its tip just past the line's end.
        var size = 7 * 1.4;
        var tip = new Point(end.X + ux * size * 0.1, end.Y + uy * size * 0.1);
        var back = new Point(tip.X - ux * size, tip.Y - uy * size);
        var lineEnd = new Point(back.X + ux * 2, back.Y + uy * 2);
        points[^1] = lineEnd;
        context.DrawGeometry(null, pen, new PolylineGeometry(points, false));
        var arrow = new PolylineGeometry([tip, new Point(back.X - uy * size / 2, back.Y + ux * size / 2), new Point(back.X + uy * size / 2, back.Y - ux * size / 2)], true);
        context.DrawGeometry(Edge, null, arrow);
    }

    /// <summary>Reads the prototype's simple paths: M x y, then H x and V y steps.</summary>
    private static List<Point> ParsePath(string path)
    {
        var parts = path.Split(' ');
        var points = new List<Point>();
        double x = 0, y = 0;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var value = double.Parse(part[1..], CultureInfo.InvariantCulture);
            switch (part[0])
            {
                case 'M':
                    x = value;
                    y = double.Parse(parts[++i], CultureInfo.InvariantCulture);
                    break;
                case 'H':
                    x = value;
                    break;
                case 'V':
                    y = value;
                    break;
            }

            points.Add(new Point(x, y));
        }

        return points;
    }

    /// <summary>Draws text with its baseline at y, like SVG's text element.</summary>
    private static void Text(DrawingContext context, FontFamily font, string text, double x, double y, double size, FontWeight weight, IBrush brush, TextAlignment align)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(font, FontStyle.Normal, weight), size, brush);
        var left = align == TextAlignment.Center ? x - formatted.Width / 2 : x;
        context.DrawText(formatted, new Point(left, y - formatted.Baseline));
    }

    private string? StageAt(Point position)
    {
        var p = new Point(position.X / Scale, position.Y / Scale);
        if (Math.Abs(p.X - 1120) + Math.Abs(p.Y - 46) <= 32)
        {
            return "decide";
        }

        return Nodes.FirstOrDefault(n => new Rect(n.X - 58, n.Lane * Lane + 24, 116, 44).Contains(p))?.Stage;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Cursor = StageAt(e.GetPosition(this)) is null ? Cursor.Default : new Cursor(StandardCursorType.Hand);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (StageAt(e.GetPosition(this)) is { } stage && Command?.CanExecute(stage) == true)
        {
            Command.Execute(stage);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        InvalidateVisual();
    }

    private static IBrush Hex(string hex) => new ImmutableSolidColorBrush(Color.Parse(hex));
}
