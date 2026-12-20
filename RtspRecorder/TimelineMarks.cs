using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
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
/// Where people, vehicles or animals were seen moving, above the viewer's timeline, drawn one of four ways
/// (<see cref="View"/>): coloured bars as long as each find lasted, where on a long period finds too short to see apart
/// that would crowd each other are drawn as one pill with their number (in their colours, in proportion) (Grouped);
/// the bars without pills (Ungrouped); a thin line where each find starts, red under the mouse (Lines); or the lines
/// <see cref="PageSize"/> at a time, newest first, <see cref="Page"/> saying which of them (Lines paged). The mouse
/// picks the nearest within <see cref="PickReach"/> pixels. Hover for a picture of what was found, what and when, with
/// buttons to save it as a clip (the card stays while the mouse goes onto it); where there are several (a pill, or
/// finds on top of each other), ‹ › on the card (or the mouse wheel) step through them. Click to watch the one the
/// card shows. <see cref="TrackLeft"/> / <see cref="TrackWidth"/> line it up with the slider's track.
/// </summary>
public sealed class TimelineMarks : FrameworkElement
{
    public static readonly Brush PersonBrush = Frozen(Color.FromRgb(0x2B, 0xB6, 0x73));
    public static readonly Brush VehicleBrush = Frozen(Color.FromRgb(0x3A, 0x96, 0xDD));
    public static readonly Brush AnimalBrush = Frozen(Color.FromRgb(0xC2, 0x39, 0xB3));

    /// <summary>The size of the picture in the hover card: the lists' pictures, which have the video's shape.</summary>
    private const double PictureWidth = 240, PictureHeight = 135;

    /// <summary>The strip's height, a find's bar's and a pill's (with its number).</summary>
    private const double StripHeight = 14, BarHeight = 8, PillHeight = 12;

    /// <summary>How far (in pixels) from a find or a pill the mouse still picks it: a short find is drawn only a few
    /// pixels wide, but needn't be hit exactly.</summary>
    private const double PickReach = 12;

    /// <summary>Finds drawn narrower than <see cref="GroupWidth"/> that come within <see cref="GroupGap"/> of each
    /// other (or of their pill) go into one pill, at least <see cref="PillMinWidth"/> wide.</summary>
    private const double GroupWidth = 6, GroupGap = 2, PillMinWidth = 14;

    /// <summary>A find's line (the Lines views), and the line under the mouse (red).</summary>
    private const double LineWidth = 2, LineHoverWidth = 4;

    /// <summary>How many finds a page has (Lines paged): 40 (a test copy can set fewer: RTSPRECORDER_TEST_PAGESIZE).</summary>
    public static int PageSize { get; } = int.TryParse(Updater.TestEnv("RTSPRECORDER_TEST_PAGESIZE"), out int n) && n > 0 ? n : 40;

    private IReadOnlyList<TimelineMark> _marks = [];

    // What the mouse is on: a group (one find, or a pill of several); the finds there (the pill's, or the finds on top
    // of each other at the mouse), in time order; and the one the card shows (‹ › on the card step through them).
    private MarkGroup? _hoverGroup;
    private List<TimelineMark> _here = [];
    private int _hereIndex;
    private TimelineMark? _hover;  // the find the card shows: _here[_hereIndex]
    private string? _hoverKey;     // which finds those are (moving along them keeps the card's choice)
    private bool _stepped;         // ‹ › (or the wheel) picked which of them the card shows

    /// <summary>One find as it's drawn, or several crowded ones drawn as one pill with their number.</summary>
    private sealed class MarkGroup
    {
        public readonly List<TimelineMark> Members = [];
        public double Left, Right; // the members' bars, together
        public Rect Rect;          // as drawn
        public bool Pill => Members.Count > 1;
    }

    private List<MarkGroup> _groups = [];
    private (IReadOnlyList<TimelineMark>, double, double, double, double, TimelineView, int)? _groupsFor;

    // The hover card, opened here rather than by WPF's tooltips: those only look for a tooltip when the mouse comes
    // onto the strip, not as it goes from mark to mark along it, and can't be clicked. Above the mark, so the timeline
    // stays in sight. It looks like a tooltip, and stays open a moment after the mouse leaves the mark, so the mouse
    // can go onto it (to its buttons); it stays while the mouse is on it.
    private readonly Popup _card = new()
    {
        Placement = PlacementMode.Top, AllowsTransparency = true, StaysOpen = true, PopupAnimation = PopupAnimation.Fade,
    };
    private readonly Border _cardBox = new() { Padding = new Thickness(8), MaxWidth = PictureWidth + 18 };
    private readonly DispatcherTimer _cardWait = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly DispatcherTimer _closeWait = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private DateTime _cardClosed = DateTime.MinValue;

    public TimelineMarks()
    {
        Height = StripHeight;
        Cursor = Cursors.Hand;
        _cardBox.SetResourceReference(Border.BackgroundProperty, "ToolTipBackground");
        _cardBox.SetResourceReference(Border.BorderBrushProperty, "ToolTipBorderBrush");
        _cardBox.SetResourceReference(Border.BorderThicknessProperty, "ToolTipBorderThemeThickness");
        _cardBox.SetResourceReference(Border.CornerRadiusProperty, "OverlayCornerRadius");
        _cardBox.SetResourceReference(TextElement.ForegroundProperty, "ToolTipForeground");
        _cardBox.SetResourceReference(TextElement.FontFamilyProperty, "ContentControlThemeFontFamily");
        _cardBox.SetResourceReference(TextElement.FontSizeProperty, "ControlContentThemeFontSize");
        _cardBox.MouseEnter += (_, _) => _closeWait.Stop();
        _cardBox.PreviewMouseWheel += (_, e) => e.Handled = WheelStep(e.Delta);
        _cardBox.MouseLeave += (_, _) => _closeWait.Start();
        _cardBox.SizeChanged += (_, _) => CentreCard();
        _card.Child = _cardBox;
        _card.PlacementTarget = this;
        _cardWait.Tick += (_, _) =>
        {
            _cardWait.Stop();
            OpenCard();
        };
        _closeWait.Tick += (_, _) =>
        {
            _closeWait.Stop();
            if (_cardBox.IsMouseOver || IsMouseOver && _hover != null) return; // on the card, or back on a mark
            CloseCard();
            if (!IsMouseOver && _hover != null)
            {
                ClearHover();
                InvalidateVisual();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) CloseCard();
        };
    }

    /// <summary>Buttons for a mark's find, under the hover card's text: Quick save and Adjust clip length. Null: none.</summary>
    public Func<TimelineMark, FrameworkElement?>? ButtonsFor { get; set; }

    /// <summary>Whether a mark's find was watched (it's drawn dimmed, and its card says so).</summary>
    public Func<TimelineMark, bool>? IsWatched { get; set; }

    private const double WatchedOpacity = 0.5;

    /// <summary>Closes the hover card (say, before a window opens from one of its buttons).</summary>
    public void HideCard() => CloseCard();

    private TimelineView _view = TimelineView.Grouped;
    private int _page;

    /// <summary>How the finds are drawn (the viewer's view button, right of them): Grouped (short finds that would
    /// crowd each other in one pill with their number), Ungrouped (a bar each), Lines (a line where each starts) or
    /// Lines paged (the lines <see cref="PageSize"/> at a time).</summary>
    public TimelineView View
    {
        get => _view;
        set
        {
            if (_view == value) return;
            _view = value;
            _page = Math.Min(_page, PageCount - 1);
            CloseCard();
            ClearHover();
            InvalidateVisual();
        }
    }

    private bool Lines => _view is TimelineView.Lines or TimelineView.LinesPaged;

    /// <summary>How many pages of finds there are (Lines paged; otherwise 1).</summary>
    public int PageCount => _view == TimelineView.LinesPaged ? Math.Max(1, (_marks.Count + PageSize - 1) / PageSize) : 1;

    /// <summary>Which page of finds is drawn (Lines paged; 0 = the newest <see cref="PageSize"/>, 1 the ones before
    /// them, and so on back).</summary>
    public int Page
    {
        get => _page;
        set
        {
            value = Math.Clamp(value, 0, PageCount - 1);
            if (_page == value) return;
            _page = value;
            CloseCard();
            ClearHover();
            InvalidateVisual();
        }
    }

    /// <summary>The page a find is on (Lines paged), or -1 if it isn't on the timeline.</summary>
    public int PageOf(TimelineMark mark)
    {
        int index = 0;
        foreach (var m in NewestFirst(_marks))
        {
            if (SameFind(m, mark)) return _view == TimelineView.LinesPaged ? index / PageSize : 0;
            index++;
        }
        return -1;
    }

    /// <summary>The finds drawn: all of them, or the page's (Lines paged).</summary>
    private IEnumerable<TimelineMark> Shown() => _view == TimelineView.LinesPaged
        ? NewestFirst(_marks).Skip(_page * PageSize).Take(PageSize)
        : _marks;

    /// <summary>The finds in the pages' order (Lines paged): the newest first, back to the oldest. (The viewer pages
    /// them the same way, for the part of the timeline each page shows.)</summary>
    public static IEnumerable<TimelineMark> NewestFirst(IEnumerable<TimelineMark> finds) => finds.OrderByDescending(m => m.Start);

    /// <summary>
    /// Where auto play starts from the hover card's buttons (or the find's menu): the find the card shows; but auto play
    /// reverse on several (a pill, or finds on top of each other) starts from the newest of them, unless ‹ › (or the
    /// mouse wheel) picked one.
    /// </summary>
    public TimelineMark AutoPlayStart(TimelineMark shown, bool forward)
    {
        if (forward || _stepped || _here.Count < 2 || !_here.Any(m => SameFind(m, shown))) return shown;
        return _here.MaxBy(m => m.Start) ?? shown;
    }

    /// <summary>Tests (a test copy only): opens the hover card on a mark, as hovering over it does.</summary>
    internal void TestOpenCard(TimelineMark find)
    {
        // (the viewer's copy of the find: this keeps its own while the timeline hardly moves)
        var group = Groups().FirstOrDefault(g => g.Members.Any(m => SameFind(m, find)));
        if (group == null) return;
        var mark = group.Members.First(m => SameFind(m, find));
        _hover = mark;
        _hoverGroup = group;
        _here = group.Pill ? [.. group.Members.OrderBy(m => m.Start)] : [mark];
        _hereIndex = Math.Max(0, _here.FindIndex(m => ReferenceEquals(m, mark)));
        _hoverKey = HereKey(group, _here);
        _stepped = false;
        StartGrowing();
        InvalidateVisual();
        OpenCard();
    }

    /// <summary>Tests (a test copy only): how the finds are drawn ("pill of 3: Person 09:36:32, …; Vehicle 10:51:34").</summary>
    internal string TestGroups() => $"({_view}{(_view == TimelineView.LinesPaged ? $", page {_page + 1} of {PageCount}" : "")}) " +
        string.Join("; ", Groups().Select(g =>
            (g.Pill ? $"pill of {g.Members.Count} ({g.Rect.Width:0} px): " : "") +
            string.Join(", ", g.Members.Select(m => $"{m.Category} {m.Start:HH:mm:ss}"))));

    /// <summary>Tests (a test copy only): where a find is drawn (the middle of its bar, pill or line), in this
    /// element's coordinates, or null if it isn't drawn (another page).</summary>
    internal Point? TestWhere(TimelineMark find) =>
        Groups().FirstOrDefault(g => g.Members.Any(m => SameFind(m, find))) is { } g
            ? new Point(g.Rect.Left + g.Rect.Width / 2, g.Rect.Top + g.Rect.Height / 2) : null;

    /// <summary>Tests (a test copy only): the find drawn red under the mouse (Lines), if any.</summary>
    internal TimelineMark? TestRed => Lines ? _hover : null;

    /// <summary>Tests (a test copy only): the card shows the next (or previous) of the finds there.</summary>
    internal void TestStep(int step) => Step(step);

    /// <summary>
    /// The mouse is on the hover card. It's a popup, a window of its own, so the panel the timeline is on doesn't count
    /// it as the mouse being over it: the full-screen viewer asks this before hiding its controls (and the card with them).
    /// </summary>
    public bool MouseOnCard => _card.IsOpen && _cardBox.IsMouseOver;

    /// <summary>Gets the picture of a mark's find (null if there's none). Without it, the card has no picture.</summary>
    public Func<TimelineMark, Task<ImageSource?>>? PictureFor { get; set; }

    /// <summary>The hover card shows the picture of what was found (the viewer's option).</summary>
    public bool ShowPictures { get; set; } = true;

    /// <summary>How far the mark under the mouse has grown (0 to 1): it grows quickly when the mouse comes onto it.</summary>
    private static readonly DependencyProperty HoverGrowProperty = DependencyProperty.Register(nameof(HoverGrow), typeof(double),
        typeof(TimelineMarks), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private double HoverGrow => (double)GetValue(HoverGrowProperty);

    /// <summary>How much bigger the mark under the mouse gets: wider (at least <see cref="HoverMinWidth"/>), and taller
    /// by this much above and below the strip.</summary>
    private const double HoverTaller = 3, HoverWider = 3, HoverMinWidth = 12;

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

    private double _trackLeft, _trackWidth;

    /// <summary>Where the slider's track starts and how long it is, in this element's coordinates (redrawn when they
    /// change: going full screen moves the track after this has been drawn at its new size).</summary>
    public double TrackLeft
    {
        get => _trackLeft;
        set
        {
            if (_trackLeft == value) return;
            _trackLeft = value;
            InvalidateVisual();
        }
    }

    public double TrackWidth
    {
        get => _trackWidth;
        set
        {
            if (_trackWidth == value) return;
            _trackWidth = value;
            InvalidateVisual();
        }
    }

    public IReadOnlyList<TimelineMark> Marks
    {
        get => _marks;
        set
        {
            if (Same(_marks, value)) return;
            _marks = value;
            _page = Math.Min(_page, PageCount - 1); // (fewer pages now)
            if (_hover != null)
            {
                // The timeline grows while recording (or moves on with the time), so its marks shift a little all the
                // time: the mark under the mouse is still the same find, and its card stays, moved with it, until the
                // mouse moves off it. A find that has gone closes its card (unless the mouse is on the card).
                var same = value.FirstOrDefault(m => SameFind(m, _hover));
                if (same != null)
                {
                    _here = [.. _here.Select(h => value.FirstOrDefault(m => SameFind(m, h))).OfType<TimelineMark>()];
                    _hover = same;
                    Groups(); // (finds the group it's in now)
                    if (_card.IsOpen)
                    {
                        _card.PlacementRectangle = CardTarget();
                        CentreCard();
                    }
                }
                else
                {
                    ClearHover();
                    if (!_cardBox.IsMouseOver) CloseCard();
                }
            }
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
        var groups = Groups();
        if (Lines)
        {
            DrawLines(dc, groups);
            return;
        }
        bool hoverPill = _hoverGroup is { Pill: true };
        // Long finds first, the short ones over them, then the pills; what the mouse is on last, bigger, on top
        foreach (var g in groups.Where(g => !g.Pill).OrderByDescending(g => g.Rect.Width))
        {
            var mark = g.Members[0];
            if (!hoverPill && ReferenceEquals(mark, _hover)) continue;
            bool watched = IsWatched?.Invoke(mark) == true;
            if (watched) dc.PushOpacity(WatchedOpacity);
            dc.DrawRoundedRectangle(BrushFor(mark.Category), null, g.Rect, 2, 2);
            if (watched) dc.Pop();
        }
        foreach (var g in groups.Where(g => g.Pill && !ReferenceEquals(g, _hoverGroup))) DrawPill(dc, g, g.Rect, null);
        if (hoverPill)
        {
            DrawPill(dc, _hoverGroup!, Grown(_hoverGroup!.Rect), HoverPen);
        }
        else if (_hover != null)
        {
            double grow = HoverGrow;
            dc.DrawRoundedRectangle(BrushFor(_hover.Category), HoverPen, Grown(RectOf(_hover)), 2 + grow, 2 + grow);
        }
    }

    /// <summary>The Lines views: a line where each find starts, in its colour (dimmed once watched); the one under the
    /// mouse red, wider and taller, on top.</summary>
    private void DrawLines(DrawingContext dc, List<MarkGroup> groups)
    {
        MarkGroup? red = null;
        foreach (var g in groups)
        {
            var mark = g.Members[0];
            if (ReferenceEquals(mark, _hover))
            {
                red = g;
                continue;
            }
            bool watched = IsWatched?.Invoke(mark) == true;
            if (watched) dc.PushOpacity(WatchedOpacity);
            dc.DrawRectangle(BrushFor(mark.Category), null, g.Rect);
            if (watched) dc.Pop();
        }
        if (red == null) return;
        double grow = HoverGrow;
        var r = red.Rect;
        double width = LineWidth + (LineHoverWidth - LineWidth) * grow;
        dc.DrawRectangle(HoverLineBrush, null,
            new Rect(r.Left + (r.Width - width) / 2, r.Top - HoverTaller * grow, width, r.Height + 2 * HoverTaller * grow));
    }

    /// <summary>Bigger, so it stands out from the marks around it (over the gap above the strip and the slider's edge).</summary>
    private Rect Grown(Rect r)
    {
        double grow = HoverGrow;
        double width = r.Width + (Math.Max(r.Width + 2 * HoverWider, HoverMinWidth) - r.Width) * grow;
        double height = r.Height + 2 * HoverTaller * grow;
        return new Rect(r.Left + (r.Width - width) / 2, r.Top - HoverTaller * grow, width, height);
    }

    /// <summary>A pill: its finds' colours in proportion (people, vehicles, animals), and how many there are. Dimmed
    /// when all of them were watched.</summary>
    private void DrawPill(DrawingContext dc, MarkGroup group, Rect rect, System.Windows.Media.Pen? outline)
    {
        bool watched = IsWatched != null && group.Members.All(IsWatched);
        if (watched) dc.PushOpacity(WatchedOpacity);
        double radius = rect.Height / 2;
        dc.PushClip(new RectangleGeometry(rect, radius, radius));
        double x = rect.Left;
        int total = group.Members.Count;
        foreach (var kind in group.Members.GroupBy(m => m.Category).OrderBy(k => k.Key))
        {
            double width = rect.Width * kind.Count() / total;
            dc.DrawRectangle(BrushFor(kind.Key), null, new Rect(x, rect.Top, width + 0.5, rect.Height));
            x += width;
        }
        dc.Pop();
        if (outline != null) dc.DrawRoundedRectangle(null, outline, rect, radius, radius);
        // The number, white with a dark edge (on any of the colours), in the middle
        var number = CountText(total).BuildGeometry(new Point(0, 0));
        var bounds = number.Bounds;
        number.Transform = new TranslateTransform(rect.Left + (rect.Width - bounds.Width) / 2 - bounds.Left,
                                                  rect.Top + (rect.Height - bounds.Height) / 2 - bounds.Top);
        dc.DrawGeometry(null, NumberEdge, number);
        dc.DrawGeometry(System.Windows.Media.Brushes.White, null, number);
        if (watched) dc.Pop();
    }

    private FormattedText CountText(int count) =>
        new(count.ToString(CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight,
            NumberFace, 9.5, System.Windows.Media.Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static readonly Typeface NumberFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly System.Windows.Media.Pen NumberEdge = FrozenPen(Color.FromArgb(0x99, 0, 0, 0), 2);
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private void StartGrowing()
    {
        BeginAnimation(HoverGrowProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
    }

    private static readonly System.Windows.Media.Pen HoverPen = FrozenPen();
    private static readonly Brush HoverLineBrush = Frozen(Color.FromRgb(0xE8, 0x11, 0x23));
    private static readonly Brush SpanBrush = Frozen(Color.FromArgb(0x55, 0xFF, 0xC8, 0x3D));
    private static readonly System.Windows.Media.Pen SpanPen = FrozenPen(Color.FromRgb(0xFF, 0xC8, 0x3D), 1);

    /// <summary>Where a find is on the strip, as long as it lasted.</summary>
    private (double X0, double X1) XOf(TimelineMark mark)
    {
        double width = Math.Max(1, TrackWidth);
        return (TrackLeft + Math.Clamp(mark.From, 0, 1) * width, TrackLeft + Math.Clamp(mark.To, 0, 1) * width);
    }

    /// <summary>A find's bar: short ones stay visible (4 pixels at least).</summary>
    private Rect BarRect(double x0, double x1)
    {
        if (x1 - x0 < 4)
        {
            double mid = (x0 + x1) / 2;
            x0 = mid - 2;
            x1 = mid + 2;
        }
        double height = Math.Min(BarHeight, Math.Max(2, ActualHeight - 2));
        return new Rect(x0, (ActualHeight - height) / 2, x1 - x0, height);
    }

    /// <summary>A find's line (the Lines views): where it starts, the strip's height (on whole pixels, to stay sharp).</summary>
    private Rect LineRect(double x) => new(Math.Round(x - LineWidth / 2), 0, LineWidth, ActualHeight);

    private Rect RectOf(TimelineMark mark)
    {
        var (x0, x1) = XOf(mark);
        return Lines ? LineRect(x0) : BarRect(x0, x1);
    }

    /// <summary>A pill: over its finds, and wide enough for its number.</summary>
    private Rect PillRect(MarkGroup group)
    {
        double width = Math.Max(group.Right - group.Left, Math.Max(PillMinWidth, CountText(group.Members.Count).Width + 8));
        double mid = (group.Left + group.Right) / 2;
        double height = Math.Min(PillHeight, Math.Max(2, ActualHeight - 2));
        return new Rect(mid - width / 2, (ActualHeight - height) / 2, width, height);
    }

    /// <summary>The finds as they're drawn: each on its own, but (Grouped) short ones that would crowd each other in one
    /// pill; in the Lines views, each a line (of the page's finds, paged). Made again when the finds, the view, the page
    /// or the strip's size change.</summary>
    private List<MarkGroup> Groups()
    {
        var key = (_marks, ActualWidth, ActualHeight, TrackLeft, TrackWidth, _view, _page);
        if (_groupsFor is { } made && made.Equals(key)) return _groups;
        var groups = new List<MarkGroup>();
        MarkGroup? open = null; // the group short finds are joining
        bool lines = Lines;
        foreach (var mark in Shown().OrderBy(m => m.From))
        {
            var (x0, x1) = XOf(mark);
            if (lines)
            {
                var line = new MarkGroup { Rect = LineRect(x0) };
                line.Left = line.Rect.Left;
                line.Right = line.Rect.Right;
                line.Members.Add(mark);
                groups.Add(line);
                continue;
            }
            var bar = BarRect(x0, x1);
            bool small = _view == TimelineView.Grouped && x1 - x0 < GroupWidth;
            if (small && open != null && bar.Left <= open.Rect.Right + GroupGap)
            {
                open.Members.Add(mark);
                open.Left = Math.Min(open.Left, bar.Left);
                open.Right = Math.Max(open.Right, bar.Right);
                open.Rect = PillRect(open);
                continue;
            }
            var group = new MarkGroup { Left = bar.Left, Right = bar.Right, Rect = bar };
            group.Members.Add(mark);
            groups.Add(group);
            open = small ? group : null;
        }
        _groups = groups;
        _groupsFor = key;

        // The find the mouse is on is in another group now (or the same one, made again)
        if (_hover is { } hover)
        {
            _hoverGroup = groups.FirstOrDefault(g => g.Members.Any(m => ReferenceEquals(m, hover)));
            if (_hoverGroup is { Pill: true } pill) _here = [.. pill.Members.OrderBy(m => m.Start)];
            else if (!_here.Any(m => ReferenceEquals(m, hover))) _here = [hover];
            _hereIndex = Math.Max(0, _here.FindIndex(m => ReferenceEquals(m, hover)));
            _hoverKey = _hoverGroup == null ? null : HereKey(_hoverGroup, _here);
        }
        return groups;
    }

    private static double Gap(Rect r, double x) => x < r.Left ? r.Left - x : x > r.Right ? x - r.Right : 0;

    /// <summary>
    /// What the mouse is on: the nearest find or pill within <see cref="PickReach"/>; the finds there (a pill's, or the
    /// finds on top of each other at the mouse), in time order; and the one the card starts with (a pill's first, or
    /// the find nearest the mouse).
    /// </summary>
    private (MarkGroup? Group, List<TimelineMark> Here, TimelineMark? First) HitTest(Point p)
    {
        var groups = Groups();
        MarkGroup? best = null;
        double bestGap = double.MaxValue, bestMid = double.MaxValue;
        foreach (var g in groups)
        {
            double gap = Gap(g.Rect, p.X);
            if (gap > PickReach) continue;
            double mid = Math.Abs(p.X - (g.Rect.Left + g.Rect.Width / 2));
            if (gap < bestGap || (gap == bestGap && mid < bestMid))
            {
                best = g;
                bestGap = gap;
                bestMid = mid;
            }
        }
        if (best == null) return (null, [], null);
        if (best.Pill)
        {
            List<TimelineMark> members = [.. best.Members.OrderBy(m => m.Start)];
            return (best, members, members[0]);
        }
        var chosen = best.Members[0];
        List<TimelineMark> here = [.. groups.Where(g => !g.Pill && Gap(g.Rect, p.X) <= 3).Select(g => g.Members[0]).OrderBy(m => m.Start)];
        if (!here.Any(m => ReferenceEquals(m, chosen))) here = [chosen];
        return (best, here, chosen);
    }

    private static string HereKey(MarkGroup group, List<TimelineMark> here) =>
        (group.Pill ? "pill:" : "") + string.Join(",", here.Select(m => $"{m.Start.Ticks}/{(int)m.Category}"));

    /// <summary>The find a click is for: the one the card shows while the mouse is still on it, else the one there.</summary>
    private TimelineMark? MarkUnder(Point p)
    {
        var (group, here, first) = HitTest(p);
        if (group == null) return null;
        return _hover != null && _hoverKey == HereKey(group, here) ? _hover : first;
    }

    private void ClearHover()
    {
        _hover = null;
        _hoverGroup = null;
        _hoverKey = null;
        _here = [];
        _hereIndex = 0;
        _stepped = false;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var (group, here, first) = HitTest(e.GetPosition(this));
        if (group != null) _closeWait.Stop();
        string? key = group == null ? null : HereKey(group, here);
        if (key == _hoverKey) return;
        _hoverKey = key;
        _hoverGroup = group;
        _here = here;
        _hover = first;
        _hereIndex = first == null ? 0 : Math.Max(0, here.FindIndex(m => ReferenceEquals(m, first)));
        _stepped = false;
        Cursor = group != null ? Cursors.Hand : null;
        InvalidateVisual();
        if (group == null)
        {
            // Off the marks: the card goes in a moment (unless the mouse goes onto it)
            _cardWait.Stop();
            if (_card.IsOpen) _closeWait.Start();
            return;
        }
        StartGrowing();
        // Straight away when going from mark to mark (or across the gap between two); after a moment the first time
        if (_card.IsOpen || DateTime.UtcNow - _cardClosed < TimeSpan.FromMilliseconds(400)) OpenCard();
        else _cardWait.Start();
    }

    private void OpenCard()
    {
        if (_hover == null || !IsVisible || Mouse.LeftButton == MouseButtonState.Pressed
            || Mouse.RightButton == MouseButtonState.Pressed) return;
        _closeWait.Stop();
        ShowCard();
        _card.VerticalOffset = -6;
        CentreCard();
        _card.IsOpen = true;
    }

    /// <summary>The card shows the find it's on (with ‹ › when there are several there), over its mark or pill.</summary>
    private void ShowCard()
    {
        if (_hover is not { } mark) return;
        _cardBox.Child = CardFor(mark, _hereIndex, _here.Count);
        _card.PlacementRectangle = CardTarget();
    }

    private Rect CardTarget() => _hoverGroup is { Pill: true } pill ? pill.Rect : _hover != null ? RectOf(_hover) : Rect.Empty;

    /// <summary>The card shows the next (or the previous) of the finds there; around again after the last.</summary>
    private void Step(int step)
    {
        if (_here.Count < 2) return;
        _hereIndex = (_hereIndex + step + _here.Count) % _here.Count;
        _hover = _here[_hereIndex];
        _stepped = true;
        ShowCard();
        CentreCard();
        InvalidateVisual();
    }

    /// <summary>The mouse wheel on the card (or on the finds while it's open) steps through the finds there, as ‹ › do.</summary>
    private bool WheelStep(int delta)
    {
        if (!_card.IsOpen || _here.Count < 2 || delta == 0) return false;
        Step(delta < 0 ? +1 : -1);
        return true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (WheelStep(e.Delta)) e.Handled = true;
        base.OnMouseWheel(e);
    }

    private Button StepButton(string glyph, string name, int step)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 12 },
            Padding = new Thickness(8, 0, 8, 0), MinWidth = 0, MinHeight = 0, Height = 26, Focusable = false, ToolTip = name,
        };
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => Step(step);
        return button;
    }

    /// <summary>Centred over the mark (the popup keeps it on the screen).</summary>
    private void CentreCard()
    {
        double width = _cardBox.ActualWidth > 0 ? _cardBox.ActualWidth : PictureWidth + 18;
        _card.HorizontalOffset = (_card.PlacementRectangle.Width - width) / 2;
    }

    private void CloseCard()
    {
        _cardWait.Stop();
        _closeWait.Stop();
        if (!_card.IsOpen) return;
        _card.IsOpen = false;
        _cardBox.Child = null;
        _cardClosed = DateTime.UtcNow;
    }

    /// <summary>
    /// The hover card: the picture of what was found (if there is one, and pictures are on), what and when, and, where
    /// there are several, which of them it is with ‹ › to step through them. The picture comes in when it's ready (made
    /// once, then kept).
    /// </summary>
    private FrameworkElement CardFor(TimelineMark mark, int index, int count)
    {
        var card = new StackPanel { Width = PictureWidth };
        var buttons = mark.File != null && mark.Event != null ? ButtonsFor?.Invoke(mark) : null;
        if (ShowPictures && PictureFor != null && mark.File != null && mark.Event != null)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            var waiting = new TextBlock
            {
                Text = "…", FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
            waiting.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            var frame = new Border
            {
                Width = PictureWidth, Height = PictureHeight, CornerRadius = new CornerRadius(4), ClipToBounds = true,
                Margin = new Thickness(0, 0, 0, 8), Child = new Grid { Children = { waiting, image } }, Cursor = Cursors.Hand,
            };
            frame.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
            // A click on the picture (not on its buttons) watches it, as a click on the mark does
            frame.MouseLeftButtonUp += (_, e) =>
            {
                if (e.Handled) return;
                e.Handled = true;
                CloseCard();
                MarkClicked?.Invoke(mark);
            };
            card.Children.Add(frame);
            _ = ShowPictureAsync(mark, image, frame);
        }
        card.Children.Add(new TextBlock { Text = Summary(mark), TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        var how = new TextBlock
        {
            Text = buttons == null ? "Click to watch, right-click to save it as a clip."
                : IsWatched?.Invoke(mark) == true ? "Watched already. Click to watch it again." : "Click to watch it.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
        };
        how.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        card.Children.Add(how);
        if (count > 1)
        {
            var which = new TextBlock
            {
                Text = $"{index + 1} of {count} here", FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0),
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            row.Children.Add(StepButton("\uE76B", "The find before", -1));
            row.Children.Add(which);
            row.Children.Add(StepButton("\uE76C", "The next find", +1));
            card.Children.Add(row);
            var spread = new TextBlock
            {
                Text = _hoverGroup is { Pill: true }
                    ? "The mouse wheel steps through them too. Another view (the button right of the finds) or a shorter period spreads them out."
                    : "The mouse wheel steps through them too. A shorter period (the button above) spreads them out.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0),
            };
            spread.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            card.Children.Add(spread);
        }
        if (buttons != null)
        {
            buttons.Margin = new Thickness(0, 10, 0, 0);
            card.Children.Add(buttons);
        }
        return card;
    }

    private async Task ShowPictureAsync(TimelineMark mark, Image image, FrameworkElement frame)
    {
        ImageSource? picture = null;
        try
        {
            picture = await PictureFor!(mark);
        }
        catch (Exception)
        {
            // (The viewer logs why.) Shown without a picture.
        }
        if (picture != null) image.Source = picture;
        else frame.Visibility = Visibility.Collapsed; // none (or not on disk yet, for the recording being made)
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        _cardWait.Stop();
        if (_card.IsOpen)
        {
            // The mark stays big while the mouse goes onto its card; the card goes in a moment if it doesn't
            _closeWait.Start();
            return;
        }
        ClearHover();
        InvalidateVisual();
    }

    // Out of the way of the click (it jumps there) and of the right-click menu
    protected override void OnMouseDown(MouseButtonEventArgs e) => CloseCard();

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (MarkUnder(e.GetPosition(this)) is { } mark)
        {
            e.Handled = true;
            MarkClicked?.Invoke(mark);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (MarkUnder(e.GetPosition(this)) is { } mark)
        {
            e.Handled = true;
            MarkRightClicked?.Invoke(mark);
        }
    }

    /// <summary>The same find (its end can move on while it's still going on).</summary>
    public static bool SameFind(TimelineMark a, TimelineMark b) =>
        a.Category == b.Category && a.Start == b.Start
        && string.Equals(a.File?.Path, b.File?.Path, StringComparison.OrdinalIgnoreCase);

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
