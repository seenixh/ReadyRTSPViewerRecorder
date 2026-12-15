using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace RtspRecorder;

/// <summary>
/// The Save a clip window's strip: pictures of the recording around the clip, the clip between two yellow ends that
/// can be dragged, what was found, and where the player is. Places along it are shares (0–1) of the time it shows,
/// drawn between <see cref="TrackLeft"/> and <see cref="TrackLeft"/> + <see cref="TrackWidth"/> (lined up with the
/// slider under it). The ends sit just outside the clip, so there has to be room for them on either side.
/// </summary>
internal sealed class ClipStrip : FrameworkElement
{
    public const double HandleWidth = 14;
    private const double FrameThickness = 3;
    private const double GrabDistance = 6;
    private const double FindsHeight = 4;
    private const double FindsGap = 4;

    private static readonly Color ClipColor = Color.FromRgb(0xFF, 0xC8, 0x3D);
    private static readonly Brush ClipBrush = Frozen(new SolidColorBrush(ClipColor));
    private static readonly Brush EmptyBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x26, 0x26, 0x26)));
    private static readonly Brush OutsideBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xA8, 0, 0, 0)));
    private static readonly Brush GripBrush = Frozen(new SolidColorBrush(Color.FromArgb(0xB0, 0x3A, 0x2A, 0x00)));
    private static readonly Brush PlayheadBrush = Frozen(new SolidColorBrush(Colors.White));
    private static readonly Pen PlayheadShadow = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x90, 0, 0, 0)), 4));
    private static readonly Pen SelectedPen = Frozen(new Pen(new SolidColorBrush(Colors.White), 2));
    private static readonly Brush MissingBrush = Frozen(new LinearGradientBrush
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(6, 6), MappingMode = BrushMappingMode.Absolute,
        SpreadMethod = GradientSpreadMethod.Repeat,
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0x70, 0x90, 0x90, 0x90), 0), new GradientStop(Color.FromArgb(0x70, 0x90, 0x90, 0x90), 0.5),
            new GradientStop(Colors.Transparent, 0.5), new GradientStop(Colors.Transparent, 1),
        },
    });

    private double _trackLeft, _trackWidth = 1;
    private (double From, double To) _clip;
    private double _playhead;
    private bool _endSelected;
    private bool? _draggingEnd;   // which end is being dragged (null: none)
    private bool _scrubbing;
    private double _grabOffset;

    public event Action<bool>? HandlePressed;
    public event Action<bool, double>? HandleMoved;
    public event Action<bool>? HandleReleased;
    /// <summary>Clicked or dragged on the pictures (not an end): where, and whether the mouse was let go.</summary>
    public event Action<double, bool>? Scrubbed;

    public ClipStrip()
    {
        ToolTip = "Drag the yellow ends to add time to the clip or take it away. Click anywhere else to watch from there.";
        ToolTipService.SetInitialShowDelay(this, 900);
    }

    public double TrackLeft
    {
        get => _trackLeft;
        set { if (_trackLeft != value) { _trackLeft = value; InvalidateVisual(); } }
    }

    public double TrackWidth
    {
        get => _trackWidth;
        set { if (_trackWidth != value) { _trackWidth = Math.Max(1, value); InvalidateVisual(); } }
    }

    /// <summary>The clip, as shares of the time shown.</summary>
    public (double From, double To) ClipSpan
    {
        get => _clip;
        set { if (_clip != value) { _clip = value; InvalidateVisual(); } }
    }

    /// <summary>Where the player is (share of the time shown).</summary>
    public double Playhead
    {
        get => _playhead;
        set { if (Math.Abs(_playhead - value) > 0.0001) { _playhead = value; InvalidateVisual(); } }
    }

    /// <summary>The end the arrow keys move (outlined).</summary>
    public bool EndSelected
    {
        get => _endSelected;
        set { if (_endSelected != value) { _endSelected = value; InvalidateVisual(); } }
    }

    /// <summary>Where nothing was recorded (striped).</summary>
    public IReadOnlyList<(double From, double To)> Missing { get; set; } = [];

    /// <summary>What was found, under the pictures.</summary>
    public IReadOnlyList<(double From, double To, Brush Brush)> Finds { get; set; } = [];

    /// <summary>The pictures along the strip (each fills its part; null until it's made).</summary>
    public IReadOnlyList<(double From, double To, ImageSource? Picture)> Pictures { get; set; } = [];

    public bool IsDragging => _draggingEnd != null || _scrubbing;

    /// <summary>Being dragged along (not by an end): the player follows.</summary>
    public bool IsScrubbing => _scrubbing;

    private double PicturesHeight => Math.Max(1, ActualHeight - FindsGap - FindsHeight);
    private double X(double share) => TrackLeft + Math.Clamp(share, 0, 1) * TrackWidth;
    private double Share(double x) => Math.Clamp((x - TrackLeft) / TrackWidth, 0, 1);

    protected override void OnRender(DrawingContext dc)
    {
        double h = PicturesHeight;
        double left = TrackLeft, right = TrackLeft + TrackWidth;
        var strip = new Rect(left, 0, right - left, h);

        dc.PushClip(new RectangleGeometry(strip, 4, 4));
        dc.DrawRectangle(EmptyBrush, null, strip);
        foreach (var (from, to, picture) in Pictures)
        {
            var cell = new Rect(X(from), 0, Math.Max(0, X(to) - X(from)), h);
            if (picture == null || cell.Width < 1) continue;
            // Fills the cell, cut to fit (like a strip of film).
            double scale = Math.Max(cell.Width / picture.Width, cell.Height / picture.Height);
            double w = picture.Width * scale, ph = picture.Height * scale;
            dc.PushClip(new RectangleGeometry(cell));
            dc.DrawImage(picture, new Rect(cell.X + (cell.Width - w) / 2, cell.Y + (cell.Height - ph) / 2, w, ph));
            dc.Pop();
        }
        foreach (var (from, to) in Missing)
        {
            var r = new Rect(X(from), 0, Math.Max(1, X(to) - X(from)), h);
            dc.DrawRectangle(EmptyBrush, null, r);
            dc.DrawRectangle(MissingBrush, null, r);
        }
        double a = X(ClipSpan.From), b = X(ClipSpan.To);
        if (a > left) dc.DrawRectangle(OutsideBrush, null, new Rect(left, 0, a - left, h));
        if (b < right) dc.DrawRectangle(OutsideBrush, null, new Rect(b, 0, right - b, h));
        dc.Pop();

        // The clip: framed in yellow, with an end on either side.
        dc.DrawRectangle(ClipBrush, null, new Rect(a, 0, Math.Max(0, b - a), FrameThickness));
        dc.DrawRectangle(ClipBrush, null, new Rect(a, h - FrameThickness, Math.Max(0, b - a), FrameThickness));
        DrawHandle(dc, new Rect(a - HandleWidth, 0, HandleWidth, h), selected: !EndSelected, start: true);
        DrawHandle(dc, new Rect(b, 0, HandleWidth, h), selected: EndSelected, start: false);

        // What was found
        double y = h + FindsGap;
        foreach (var (from, to, brush) in Finds)
        {
            double fa = X(from), fb = Math.Max(fa + 3, X(to));
            dc.DrawRoundedRectangle(brush, null, new Rect(fa, y, fb - fa, FindsHeight), 2, 2);
        }

        // Where the player is
        double p = X(Playhead);
        dc.DrawLine(PlayheadShadow, new Point(p, 1), new Point(p, h - 1));
        dc.DrawRectangle(PlayheadBrush, null, new Rect(p - 1, -2, 2, h + 4));
    }

    private static void DrawHandle(DrawingContext dc, Rect r, bool selected, bool start)
    {
        // Rounded on the outside only, flush with the clip on the inside.
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            const double radius = 5;
            if (start)
            {
                g.BeginFigure(new Point(r.Right, r.Top), true, true);
                g.LineTo(new Point(r.Left + radius, r.Top), false, false);
                g.ArcTo(new Point(r.Left, r.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Counterclockwise, false, false);
                g.LineTo(new Point(r.Left, r.Bottom - radius), false, false);
                g.ArcTo(new Point(r.Left + radius, r.Bottom), new Size(radius, radius), 0, false, SweepDirection.Counterclockwise, false, false);
                g.LineTo(new Point(r.Right, r.Bottom), false, false);
            }
            else
            {
                g.BeginFigure(new Point(r.Left, r.Top), true, true);
                g.LineTo(new Point(r.Right - radius, r.Top), false, false);
                g.ArcTo(new Point(r.Right, r.Top + radius), new Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
                g.LineTo(new Point(r.Right, r.Bottom - radius), false, false);
                g.ArcTo(new Point(r.Right - radius, r.Bottom), new Size(radius, radius), 0, false, SweepDirection.Clockwise, false, false);
                g.LineTo(new Point(r.Left, r.Bottom), false, false);
            }
        }
        geometry.Freeze();
        dc.DrawGeometry(ClipBrush, selected ? SelectedPen : null, geometry);

        // Grip lines
        double cx = r.Left + r.Width / 2, cy = r.Top + r.Height / 2;
        dc.DrawRectangle(GripBrush, null, new Rect(cx - 2.5, cy - 9, 1.5, 18));
        dc.DrawRectangle(GripBrush, null, new Rect(cx + 1, cy - 9, 1.5, 18));
    }

    // ------------------------------------------------------------------ mouse

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) =>
        new PointHitTestResult(this, hit.HitPoint); // the whole strip (its ends reach a little past the pictures)

    /// <summary>The end at <paramref name="x"/>, if there's one there (the nearer one when they're close together).</summary>
    private bool? HandleAt(double x)
    {
        double a = X(ClipSpan.From), b = X(ClipSpan.To);
        bool onStart = x >= a - HandleWidth - GrabDistance && x <= a + GrabDistance;
        bool onEnd = x >= b - GrabDistance && x <= b + HandleWidth + GrabDistance;
        if (onStart && onEnd) return Math.Abs(x - (b + HandleWidth / 2)) < Math.Abs(x - (a - HandleWidth / 2));
        return onStart ? false : onEnd ? true : null;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        double x = e.GetPosition(this).X;
        if (HandleAt(x) is { } end)
        {
            _draggingEnd = end;
            _grabOffset = x - X(end ? ClipSpan.To : ClipSpan.From);
            HandlePressed?.Invoke(end);
        }
        else
        {
            _scrubbing = true;
            Scrubbed?.Invoke(Share(x), false);
        }
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        double x = e.GetPosition(this).X;
        if (_draggingEnd is { } end) HandleMoved?.Invoke(end, Share(x - _grabOffset));
        else if (_scrubbing) Scrubbed?.Invoke(Share(x), false);
        else Cursor = HandleAt(x) != null ? Cursors.SizeWE : Cursors.Hand;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (IsMouseCaptured) ReleaseMouseCapture(); // (finishes in OnLostMouseCapture)
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_draggingEnd is { } end)
        {
            _draggingEnd = null;
            HandleReleased?.Invoke(end);
        }
        else if (_scrubbing)
        {
            _scrubbing = false;
            Scrubbed?.Invoke(Share(e.GetPosition(this).X), true);
        }
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
