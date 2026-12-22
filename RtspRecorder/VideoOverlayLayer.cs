using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using RtspRecorder.Services;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RtspRecorder;

/// <summary>
/// Draws the date/time and text overlay over the live picture, where the recording will have it. It sits in a
/// VideoView's overlay, scaled to the part of the view the picture fills.
/// </summary>
public sealed class VideoOverlayLayer : FrameworkElement
{
    private readonly DispatcherTimer _clock;
    private OverlaySettings? _settings;
    private Size _videoSize;
    private DateTime? _fixedTime;
    private long _drawnSecond = -1;
    private bool _showText = true;
    private bool _coverLetterbox;

    public VideoOverlayLayer()
    {
        IsHitTestVisible = false;
        _clock = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(200) };
        _clock.Tick += (_, _) =>
        {
            // Redraw when the shown second changes (only matters while the date/time is on).
            if (!_showText || _fixedTime != null || _settings?.Timestamp.IsShown != true || Visibility != Visibility.Visible) return;
            if (DateTime.Now.Ticks / TimeSpan.TicksPerSecond != _drawnSecond) InvalidateVisual();
        };
        Loaded += (_, _) => _clock.Start();
        Unloaded += (_, _) => _clock.Stop();
    }

    /// <summary>What to draw. Set to null when the window closes, so the settings don't keep this element alive.</summary>
    public OverlaySettings? Settings
    {
        get => _settings;
        set
        {
            if (ReferenceEquals(_settings, value)) return;
            if (_settings != null) _settings.Changed -= OnSettingsChanged;
            _settings = value;
            if (_settings != null) _settings.Changed += OnSettingsChanged;
            InvalidateVisual();
        }
    }

    /// <summary>Draw the date/time and text (otherwise only the black bars, if those are on).</summary>
    public bool ShowText
    {
        get => _showText;
        set
        {
            if (_showText == value) return;
            _showText = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Paint the bars around the picture black. The video player doesn't repaint them when the view gets
    /// smaller (a narrower window, the recordings list opening), so old pixels would otherwise stay there.
    /// </summary>
    public bool CoverLetterbox
    {
        get => _coverLetterbox;
        set
        {
            if (_coverLetterbox == value) return;
            _coverLetterbox = value;
            InvalidateVisual();
        }
    }

    /// <summary>
    /// The picture's display size: pixels, widened for non-square pixels (see <see cref="DisplaySize"/>).
    /// Empty = not known yet (text then assumes 16:9, and no bars are drawn).
    /// </summary>
    public Size VideoSize
    {
        get => _videoSize;
        set
        {
            if (_videoSize == value) return;
            _videoSize = value;
            InvalidateVisual();
        }
    }

    /// <summary>Show this moment instead of the current time (a paused live picture).</summary>
    public DateTime? FixedTime
    {
        get => _fixedTime;
        set
        {
            if (_fixedTime == value) return;
            _fixedTime = value;
            InvalidateVisual();
        }
    }

    private void OnSettingsChanged() => Dispatcher.InvokeAsync(InvalidateVisual);

    /// <summary>The playing video's display size (pixel aspect applied), or Empty if it isn't known yet.</summary>
    public static Size DisplaySize(LibVLCSharp.Shared.MediaPlayer player)
    {
        try
        {
            uint width = 0, height = 0;
            if (!player.Size(0, ref width, ref height) || width == 0 || height == 0) return Size.Empty;

            double pixelAspect = 1;
            using var media = player.Media;
            if (media != null)
            {
                foreach (var track in media.Tracks)
                {
                    if (track.TrackType != LibVLCSharp.Shared.TrackType.Video) continue;
                    var video = track.Data.Video;
                    if (video.SarNum > 0 && video.SarDen > 0) pixelAspect = (double)video.SarNum / video.SarDen;
                    break;
                }
            }
            return new Size(width * pixelAspect, height);
        }
        catch
        {
            return Size.Empty;
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var picture = PictureRect();
        _picture = picture;
        _blocks.Clear();
        if (_coverLetterbox && !_videoSize.IsEmpty && _videoSize.Width > 0) DrawBars(dc, picture);

        var settings = _settings;
        if (!_showText || settings == null) return;
        var items = settings.ShownItems;
        if (items.Count == 0) return;
        if (picture.Height < 20 || picture.Width < 20) return;

        var now = _fixedTime ?? DateTime.Now;
        _drawnSecond = now.Ticks / TimeSpan.TicksPerSecond;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double unit = picture.Height / 1080;              // sizes are pixels at 1080p
        _videoHeight = _videoSize.Height > 0 ? _videoSize.Height : 1080;
        _videoPixel = picture.Height / _videoHeight;      // the outline and the background's edge are in video pixels

        dc.PushClip(new RectangleGeometry(picture));
        foreach (var item in items)
        {
            var lines = item.PreviewLines(now);
            if (lines.Count == 0) continue;

            var (_, bold) = FontCatalog.FindFile(item.FontFamily, item.Bold);
            var typeface = new Typeface(new FontFamily(item.FontFamily), FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            double em = item.Size * unit;
            double lineHeight = em * FontCatalog.LineSpacing(item.FontFamily);
            double border = item.OutlineWidth * _videoPixel;
            var (marginX, marginY) = Margins(item);
            var fill = ToBrush(item.Color);
            var outline = item.OutlineWidth > 0
                ? new Pen(ToBrush(item.OutlineColor), 2 * border) { LineJoin = PenLineJoin.Round }
                : null;

            // The lines' letters, laid out under each other and lined up with each other.
            var texts = lines.Select(l => new FormattedText(l, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                typeface, em, fill, pixelsPerDip)).ToList();
            double blockWidth = texts.Max(t => t.WidthIncludingTrailingWhitespace);
            var letters = new GeometryGroup();
            for (int i = 0; i < texts.Count; i++)
            {
                double width = texts[i].WidthIncludingTrailingWhitespace;
                double lineX = item.Align switch
                {
                    OverlayAlign.Center => (blockWidth - width) / 2,
                    OverlayAlign.Right => blockWidth - width,
                    _ => 0,
                };
                letters.Children.Add(texts[i].BuildGeometry(new Point(lineX, i * lineHeight)));
            }
            var ink = letters.Bounds;
            if (ink.IsEmpty || ink.Width <= 0 || ink.Height <= 0) continue;

            // Placed as FFmpeg measures text (as wide as the longest line, as high as the letters; so it doesn't move
            // from second to second), kept inside the picture with the outline and the background.
            var place = OverlayLayout.Place(item, items);
            double anchorX = picture.Left + place.X * picture.Width;
            double left = place.Column switch
            {
                0 => anchorX,
                1 => anchorX - blockWidth / 2,
                _ => anchorX - blockWidth,
            };
            double anchorY = picture.Top + place.Y * picture.Height;
            double offset = place.Offset * unit;
            double top = place.Anchor switch
            {
                VerticalAnchor.Top => anchorY + offset,
                VerticalAnchor.Bottom => anchorY - offset - ink.Height,
                VerticalAnchor.Center => anchorY - ink.Height / 2,
                _ => anchorY + offset,
            };
            left = KeepWithin(left, picture.Left + marginX, picture.Right - marginX - blockWidth);
            top = KeepWithin(top, picture.Top + marginY, picture.Bottom - marginY - ink.Height);
            var placed = new Rect(left, top, blockWidth, ink.Height);
            var grab = Rect.Inflate(placed, Math.Max(6, marginX), Math.Max(6, marginY));
            _blocks.Add((item, placed, grab));
            if (item.HasBackground) dc.DrawRectangle(ToBrush(item.BackgroundColor, item.BackgroundOpacity), null, Rect.Inflate(placed, marginX, marginY));

            if (_allowDrag)
            {
                // An almost invisible fill makes the whole block grabbable (fully clear pixels let the mouse through).
                dc.DrawRectangle(GrabBrush, null, grab);
            }

            dc.PushTransform(new TranslateTransform(left, top - ink.Top));
            if (outline != null) dc.DrawGeometry(null, outline, letters);
            dc.DrawGeometry(fill, null, letters);
            dc.Pop();

            if (_allowDrag && (ReferenceEquals(item, _hoverItem) || ReferenceEquals(item, _dragItem)))
            {
                dc.DrawRectangle(null, FramePenLight, grab);
                dc.DrawRectangle(null, FramePenDark, grab);
            }
        }
        dc.Pop();
    }

    /// <summary>The room around a block's letters (outline and background), in this element's units.</summary>
    private (double X, double Y) Margins(OverlayItem item)
    {
        var (x, y) = item.MarginPixels(_videoHeight);
        return (x * _videoPixel, y * _videoPixel);
    }

    private static double KeepWithin(double value, double min, double max) => max < min ? min : Math.Clamp(value, min, max);

    // ------------------------------------------------------------------ dragging (main window preview)

    private static readonly Brush GrabBrush = Frozen(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));
    private static readonly Pen FramePenLight = Frozen(new Pen(System.Windows.Media.Brushes.White, 1));
    private static readonly Pen FramePenDark = Frozen(new Pen(System.Windows.Media.Brushes.Black, 1) { DashStyle = DashStyles.Dash });

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    /// <summary>The blocks as drawn: where the letters are, and where the mouse can take hold of them.</summary>
    private readonly List<(OverlayItem Item, Rect Letters, Rect Grab)> _blocks = [];
    private Rect _picture;
    private double _videoHeight = 1080;
    private double _videoPixel = 1;
    private bool _allowDrag;
    private OverlayItem? _hoverItem;
    private OverlayItem? _dragItem;
    private Point _dragStart;
    private Rect _dragStartRect;

    /// <summary>The date/time and text can be dragged to a new place (sets their fine position).</summary>
    public bool AllowDrag
    {
        get => _allowDrag;
        set
        {
            _allowDrag = value;
            IsHitTestVisible = value;
            InvalidateVisual();
        }
    }

    private OverlayItem? BlockAt(Point point)
    {
        for (int i = _blocks.Count - 1; i >= 0; i--)
            if (_blocks[i].Grab.Contains(point)) return _blocks[i].Item;
        return null;
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters hit) =>
        _allowDrag && BlockAt(hit.HitPoint) != null ? new PointHitTestResult(this, hit.HitPoint) : null;

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        var point = e.GetPosition(this);
        var item = BlockAt(point);
        if (item == null) return;
        _dragItem = item;
        _dragStart = point;
        _dragStartRect = _blocks.First(b => ReferenceEquals(b.Item, item)).Letters;
        CaptureMouse();
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (_dragItem != null && IsMouseCaptured)
        {
            var rect = _dragStartRect;
            rect.Offset(point - _dragStart);
            MoveBlock(_dragItem, rect);
            return;
        }

        var hover = BlockAt(point);
        if (ReferenceEquals(hover, _hoverItem)) return;
        _hoverItem = hover;
        Cursor = hover != null ? System.Windows.Input.Cursors.SizeAll : null;
        ToolTip = hover != null ? "Drag to move it" : null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_dragItem == null) return;
        _dragItem = null;
        ReleaseMouseCapture();
        e.Handled = true;
        InvalidateVisual();

        // Taking the mouse made the overlay (a window of its own) the active window: give it back to the window
        // underneath, so typing goes there again.
        if (Window.GetWindow(this) is { Owner: { } owner } overlay && !ReferenceEquals(overlay, owner)) owner.Activate();
    }

    protected override void OnLostMouseCapture(System.Windows.Input.MouseEventArgs e)
    {
        _dragItem = null;
        base.OnLostMouseCapture(e);
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        if (_dragItem == null && _hoverItem != null)
        {
            _hoverItem = null;
            Cursor = null;
            InvalidateVisual();
        }
        base.OnMouseLeave(e);
    }

    /// <summary>
    /// Gives <paramref name="item"/> the fine position that puts its letters at <paramref name="letters"/> (in this
    /// element's coordinates), kept inside the picture with the outline and the background.
    /// </summary>
    internal void MoveBlock(OverlayItem item, Rect letters)
    {
        var picture = _picture;
        if (picture.Width < 1 || picture.Height < 1) return;
        var (marginX, marginY) = Margins(item);
        double left = KeepWithin(letters.Left, picture.Left + marginX, picture.Right - marginX - letters.Width);
        double top = KeepWithin(letters.Top, picture.Top + marginY, picture.Bottom - marginY - letters.Height);

        // The fine position is where the side of the text named by its position goes (see OverlayItem.X / Y).
        int column = (int)item.Position % 3, row = (int)item.Position / 3;
        double x = column switch { 0 => left, 1 => left + letters.Width / 2, _ => left + letters.Width };
        double y = row switch { 0 => top, 1 => top + letters.Height / 2, _ => top + letters.Height };
        item.X = (x - picture.Left) / picture.Width;
        item.Y = (y - picture.Top) / picture.Height;
    }

    /// <summary>Where the letters of <paramref name="item"/> were last drawn (for tests).</summary>
    internal Rect? LettersOf(OverlayItem item) =>
        _blocks.Where(b => ReferenceEquals(b.Item, item)).Select(b => (Rect?)b.Letters).FirstOrDefault();

    private void DrawBars(DrawingContext dc, Rect picture)
    {
        double width = ActualWidth, height = ActualHeight;
        // Stay a pixel clear of the picture so rounding never covers its edge.
        double top = Math.Floor(picture.Top) - 1, bottom = Math.Ceiling(picture.Bottom) + 1;
        double left = Math.Floor(picture.Left) - 1, right = Math.Ceiling(picture.Right) + 1;
        var black = System.Windows.Media.Brushes.Black;
        if (top > 0) dc.DrawRectangle(black, null, new Rect(0, 0, width, top));
        if (bottom < height) dc.DrawRectangle(black, null, new Rect(0, bottom, width, height - bottom));
        if (left > 0) dc.DrawRectangle(black, null, new Rect(0, 0, left, height));
        if (right < width) dc.DrawRectangle(black, null, new Rect(right, 0, width - right, height));
    }

    /// <summary>The part of this element the picture fills (the video player letterboxes it).</summary>
    private Rect PictureRect()
    {
        double width = ActualWidth, height = ActualHeight;
        double aspect = !_videoSize.IsEmpty && _videoSize.Width > 0 && _videoSize.Height > 0 ? _videoSize.Width / _videoSize.Height : 16.0 / 9;
        double w = width, h = width / aspect;
        if (h > height)
        {
            h = height;
            w = height * aspect;
        }
        return new Rect((width - w) / 2, (height - h) / 2, w, h);
    }

    private static Brush ToBrush(string hex, int opacityPercent = 100)
    {
        try
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)) { Opacity = opacityPercent / 100.0 };
            brush.Freeze();
            return brush;
        }
        catch
        {
            return System.Windows.Media.Brushes.White;
        }
    }
}
