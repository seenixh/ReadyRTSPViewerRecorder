using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
/// Coloured bars above the viewer's timeline where people, vehicles or animals were seen moving. Hover for a picture
/// of what was found, what and when, with buttons to save it as a clip (the card stays while the mouse goes onto it);
/// click to jump there. <see cref="TrackLeft"/> / <see cref="TrackWidth"/> line it
/// up with the slider's track.
/// </summary>
public sealed class TimelineMarks : FrameworkElement
{
    public static readonly Brush PersonBrush = Frozen(Color.FromRgb(0x2B, 0xB6, 0x73));
    public static readonly Brush VehicleBrush = Frozen(Color.FromRgb(0x3A, 0x96, 0xDD));
    public static readonly Brush AnimalBrush = Frozen(Color.FromRgb(0xC2, 0x39, 0xB3));

    /// <summary>The size of the picture in the hover card: the lists' pictures, which have the video's shape.</summary>
    private const double PictureWidth = 240, PictureHeight = 135;

    private IReadOnlyList<TimelineMark> _marks = [];
    private TimelineMark? _hover;
    private int _hoverOthers;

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
        Height = 8;
        Cursor = Cursors.Hand;
        _cardBox.SetResourceReference(Border.BackgroundProperty, "ToolTipBackground");
        _cardBox.SetResourceReference(Border.BorderBrushProperty, "ToolTipBorderBrush");
        _cardBox.SetResourceReference(Border.BorderThicknessProperty, "ToolTipBorderThemeThickness");
        _cardBox.SetResourceReference(Border.CornerRadiusProperty, "OverlayCornerRadius");
        _cardBox.SetResourceReference(TextElement.ForegroundProperty, "ToolTipForeground");
        _cardBox.SetResourceReference(TextElement.FontFamilyProperty, "ContentControlThemeFontFamily");
        _cardBox.SetResourceReference(TextElement.FontSizeProperty, "ControlContentThemeFontSize");
        _cardBox.MouseEnter += (_, _) => _closeWait.Stop();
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
                _hover = null;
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

    /// <summary>Closes the hover card (say, before a window opens from one of its buttons).</summary>
    public void HideCard() => CloseCard();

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
            if (_hover != null)
            {
                // The mark under the mouse may have gone (or moved): its card closes, and the next move opens the new
                // one. A card the mouse is on stays (its find is still there), until the mouse leaves it.
                _hover = null;
                if (!_cardBox.IsMouseOver) CloseCard();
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
        TimelineMark? hover = null;
        foreach (var mark in _marks)
        {
            if (ReferenceEquals(mark, _hover)) hover = mark; // drawn last, on top of its neighbours
            else dc.DrawRoundedRectangle(BrushFor(mark.Category), null, RectOf(mark), 2, 2);
        }
        if (hover != null)
        {
            // Bigger, so it stands out from the marks around it (over the gap above the strip and the slider's edge)
            var r = RectOf(hover);
            double grow = HoverGrow;
            double width = r.Width + (Math.Max(r.Width + 2 * HoverWider, HoverMinWidth) - r.Width) * grow;
            double height = r.Height + 2 * HoverTaller * grow;
            var big = new Rect(r.Left + (r.Width - width) / 2, r.Top - HoverTaller * grow, width, height);
            dc.DrawRoundedRectangle(BrushFor(hover.Category), HoverPen, big, 2 + grow, 2 + grow);
        }
    }

    private void StartGrowing()
    {
        BeginAnimation(HoverGrowProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
        });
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

    private TimelineMark? MarkAt(Point p) => MarksAt(p).Nearest;

    /// <summary>The mark nearest the mouse, and how many others are under it too.</summary>
    private (TimelineMark? Nearest, int Others) MarksAt(Point p)
    {
        TimelineMark? best = null;
        double bestDistance = double.MaxValue;
        int found = 0;
        foreach (var mark in _marks)
        {
            var r = RectOf(mark);
            r.Inflate(3, 4);
            if (!r.Contains(p)) continue;
            found++;
            double d = Math.Abs(p.X - (r.Left + r.Width / 2));
            if (d < bestDistance)
            {
                bestDistance = d;
                best = mark;
            }
        }
        return (best, Math.Max(0, found - 1));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var (mark, others) = MarksAt(e.GetPosition(this));
        if (mark != null) _closeWait.Stop();
        if (ReferenceEquals(mark, _hover)) return;
        _hover = mark;
        _hoverOthers = others;
        Cursor = mark != null ? Cursors.Hand : null;
        InvalidateVisual();
        if (mark == null)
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
        if (_hover is not { } mark || !IsVisible || Mouse.LeftButton == MouseButtonState.Pressed
            || Mouse.RightButton == MouseButtonState.Pressed) return;
        _closeWait.Stop();
        _cardBox.Child = CardFor(mark, _hoverOthers);
        _card.PlacementRectangle = RectOf(mark);
        _card.VerticalOffset = -6;
        CentreCard();
        _card.IsOpen = true;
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
    /// The hover card: the picture of what was found (if there is one, and pictures are on), what and when, and how
    /// many other marks are at the same spot. The picture comes in when it's ready (made once, then kept).
    /// </summary>
    private FrameworkElement CardFor(TimelineMark mark, int others)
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
            Text = buttons == null ? "Click to watch, right-click to save it as a clip." : "Click to watch it.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 2, 0, 0),
        };
        how.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        card.Children.Add(how);
        if (others > 0)
        {
            var more = new TextBlock
            {
                Text = $"And {others} more here. A shorter period (the button above) spreads them out.",
                TextWrapping = TextWrapping.Wrap, FontSize = 12, Margin = new Thickness(0, 4, 0, 0),
            };
            more.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
            card.Children.Add(more);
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
        _hover = null;
        InvalidateVisual();
    }

    // Out of the way of the click (it jumps there) and of the right-click menu
    protected override void OnMouseDown(MouseButtonEventArgs e) => CloseCard();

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
