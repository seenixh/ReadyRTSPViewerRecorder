using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using RtspRecorder.Services.Detection;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RtspRecorder;

/// <summary>
/// One stretch of activity on the timeline: shares (0..1) of the timeline's length, and the recording and find it
/// comes from (for its picture and for saving it as a clip).
/// </summary>
public sealed record TimelineMark(DetectionCategory Category, double From, double To, DateTime Start, DateTime End, int Count,
    RecordingFile? File = null, DetectedEvent? Event = null);

/// <summary>
/// Coloured bars above the viewer's timeline where people, vehicles or animals were seen moving. Hover for what
/// and when; click to jump there. <see cref="TrackLeft"/> / <see cref="TrackWidth"/> line it up with the slider's track.
/// </summary>
public sealed class TimelineMarks : FrameworkElement
{
    public static readonly Brush PersonBrush = Frozen(Color.FromRgb(0x2B, 0xB6, 0x73));
    public static readonly Brush VehicleBrush = Frozen(Color.FromRgb(0x3A, 0x96, 0xDD));
    public static readonly Brush AnimalBrush = Frozen(Color.FromRgb(0xC2, 0x39, 0xB3));

    private IReadOnlyList<TimelineMark> _marks = [];
    private TimelineMark? _hover;

    public TimelineMarks()
    {
        Height = 8;
        Cursor = Cursors.Hand;
        System.Windows.Controls.ToolTipService.SetInitialShowDelay(this, 150);
    }

    /// <summary>A mark was clicked.</summary>
    public event Action<TimelineMark>? MarkClicked;

    /// <summary>A mark was right-clicked (for its menu).</summary>
    public event Action<TimelineMark>? MarkRightClicked;

    private (double From, double To)? _span;

    /// <summary>A stretch shown lightly behind the marks (shares of the timeline): the clip being marked. Null for none.</summary>
    public (double From, double To)? Span
    {
        get => _span;
        set
        {
            if (_span == value) return;
            _span = value;
            InvalidateVisual();
        }
    }

    /// <summary>Where the slider's track starts and how long it is, in this element's coordinates.</summary>
    public double TrackLeft { get; set; }
    public double TrackWidth { get; set; }

    public IReadOnlyList<TimelineMark> Marks
    {
        get => _marks;
        set
        {
            if (Same(_marks, value)) return;
            _marks = value;
            InvalidateVisual();
        }
    }

    public static Brush BrushFor(DetectionCategory category) => category switch
    {
        DetectionCategory.Person => PersonBrush,
        DetectionCategory.Vehicle => VehicleBrush,
        _ => AnimalBrush,
    };

    /// <summary>"Person", "2 vehicles" …</summary>
    public static string What(TimelineMark m) => m.Category switch
    {
        DetectionCategory.Person => m.Count > 1 ? $"{m.Count} people" : "Person",
        DetectionCategory.Vehicle => m.Count > 1 ? $"{m.Count} vehicles" : "Vehicle",
        _ => m.Count > 1 ? $"{m.Count} animals" : "Animal",
    };

    /// <summary>"Person, 14:05:10–14:05:31."</summary>
    public static string Summary(TimelineMark m)
    {
        var day = m.Start.Date == DateTime.Today ? "" : m.Start.ToString("ddd d MMM ");
        return $"{What(m)}, {day}{m.Start:HH:mm:ss}–{m.End:HH:mm:ss}.";
    }

    public static string Describe(TimelineMark m) => Summary(m) + " Click to watch, right-click to save it as a clip.";

    protected override void OnRender(DrawingContext dc)
    {
        // Transparent background so the whole strip shows tooltips and takes clicks.
        dc.DrawRectangle(System.Windows.Media.Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        if (_span is { } span)
        {
            double width = Math.Max(1, TrackWidth);
            double x0 = TrackLeft + Math.Clamp(Math.Min(span.From, span.To), 0, 1) * width;
            double x1 = TrackLeft + Math.Clamp(Math.Max(span.From, span.To), 0, 1) * width;
            dc.DrawRectangle(SpanBrush, SpanPen, new Rect(x0, 0, Math.Max(2, x1 - x0), ActualHeight));
        }
        foreach (var mark in _marks)
        {
            var r = RectOf(mark);
            dc.DrawRoundedRectangle(BrushFor(mark.Category), ReferenceEquals(mark, _hover) ? HoverPen : null, r, 2, 2);
        }
    }

    private static readonly System.Windows.Media.Pen HoverPen = FrozenPen();
    private static readonly Brush SpanBrush = Frozen(Color.FromArgb(0x55, 0xFF, 0xC8, 0x3D));
    private static readonly System.Windows.Media.Pen SpanPen = FrozenPen(Color.FromRgb(0xFF, 0xC8, 0x3D), 1);

    private Rect RectOf(TimelineMark mark)
    {
        double width = Math.Max(1, TrackWidth);
        double x0 = TrackLeft + Math.Clamp(mark.From, 0, 1) * width;
        double x1 = TrackLeft + Math.Clamp(mark.To, 0, 1) * width;
        if (x1 - x0 < 4) // short events stay visible and clickable
        {
            double mid = (x0 + x1) / 2;
            x0 = mid - 2;
            x1 = mid + 2;
        }
        return new Rect(x0, 1, x1 - x0, Math.Max(2, ActualHeight - 2));
    }

    private TimelineMark? MarkAt(Point p)
    {
        TimelineMark? best = null;
        double bestDistance = double.MaxValue;
        foreach (var mark in _marks)
        {
            var r = RectOf(mark);
            r.Inflate(3, 4);
            if (!r.Contains(p)) continue;
            double d = Math.Abs(p.X - (r.Left + r.Width / 2));
            if (d < bestDistance)
            {
                bestDistance = d;
                best = mark;
            }
        }
        return best;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var mark = MarkAt(e.GetPosition(this));
        if (ReferenceEquals(mark, _hover)) return;
        _hover = mark;
        ToolTip = mark != null ? Describe(mark) : null;
        Cursor = mark != null ? Cursors.Hand : null;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _hover = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (MarkAt(e.GetPosition(this)) is { } mark)
        {
            e.Handled = true;
            MarkClicked?.Invoke(mark);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (MarkAt(e.GetPosition(this)) is { } mark)
        {
            e.Handled = true;
            MarkRightClicked?.Invoke(mark);
        }
    }

    private static bool Same(IReadOnlyList<TimelineMark> a, IReadOnlyList<TimelineMark> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].Category != b[i].Category || Math.Abs(a[i].From - b[i].From) > 0.0005 || Math.Abs(a[i].To - b[i].To) > 0.0005 || a[i].Count != b[i].Count)
                return false;
        }
        return true;
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static System.Windows.Media.Pen FrozenPen()
    {
        var p = new System.Windows.Media.Pen(System.Windows.Media.Brushes.White, 1.5);
        p.Freeze();
        return p;
    }

    private static System.Windows.Media.Pen FrozenPen(Color color, double thickness)
    {
        var p = new System.Windows.Media.Pen(new SolidColorBrush(color), thickness);
        p.Freeze();
        return p;
    }
}
