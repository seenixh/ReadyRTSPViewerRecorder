using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using RtspRecorder.Services.Detection;
using Point = System.Windows.Point;

namespace RtspRecorder;

/// <summary>
/// Lets the user drag boxes over a picture from the camera: the parts where nothing is marked
/// (<see cref="DetectionOptions.Ignore"/>). A click on a box removes it.
/// </summary>
public partial class IgnoreAreasDialog : Window
{
    /// <summary>Smallest box, as a share of the picture's width and height.</summary>
    private const double Smallest = 0.03;
    private const int Most = 12;

    private static readonly Brush AreaFill = Frozen(new SolidColorBrush(Color.FromArgb(0x66, 0xC4, 0x2B, 0x1C)));
    private static readonly Brush AreaStroke = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x6B, 0x5B)));

    private readonly int _width, _height;
    private readonly List<Rect> _areas = [];  // in picture pixels
    private Point? _anchor;
    private Rect? _drag;

    public IgnoreAreasDialog(BitmapSource picture, IReadOnlyList<NormBox> current)
    {
        InitializeComponent();
        _width = picture.PixelWidth;
        _height = picture.PixelHeight;
        PictureImage.Source = picture;
        // The grid works in picture pixels; the Viewbox scales it to the window.
        PictureGrid.Width = _width;
        PictureGrid.Height = _height;
        AreasCanvas.Width = _width;
        AreasCanvas.Height = _height;
        DragRect.StrokeThickness = Math.Max(2, _width / 400.0);
        foreach (var a in current)
        {
            var r = new Rect(a.X * _width, a.Y * _height, a.W * _width, a.H * _height);
            r.Intersect(new Rect(0, 0, _width, _height));
            if (!r.IsEmpty && r.Width >= 1 && r.Height >= 1) _areas.Add(r);
        }
        Redraw();
    }

    /// <summary>The areas as shares of the picture (empty for none).</summary>
    public List<NormBox> Areas { get; private set; } = [];

    private void Picture_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _anchor = Inside(e.GetPosition(PictureGrid));
        _drag = null;
        PictureGrid.CaptureMouse();
        e.Handled = true;
    }

    private void Picture_MouseMove(object sender, MouseEventArgs e)
    {
        if (_anchor is not { } anchor || !PictureGrid.IsMouseCaptured) return;
        var p = Inside(e.GetPosition(PictureGrid));
        // A small wobble is still a click.
        if (_drag == null && (p - anchor).Length < Math.Max(4, _width / 200.0)) return;
        _drag = new Rect(anchor, p);
        Redraw();
    }

    private void Picture_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_anchor == null) return;
        PictureGrid.ReleaseMouseCapture();
    }

    private void Picture_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_anchor is not { } anchor) return;
        _anchor = null;
        if (_drag is { } d)
        {
            if (d.Width >= Smallest * _width && d.Height >= Smallest * _height && _areas.Count < Most) _areas.Add(d);
        }
        else
        {
            // A click: removes the newest area under it.
            int hit = _areas.FindLastIndex(a => a.Contains(anchor));
            if (hit >= 0) _areas.RemoveAt(hit);
        }
        _drag = null;
        Redraw();
    }

    private Point Inside(Point p) => new(Math.Clamp(p.X, 0, _width), Math.Clamp(p.Y, 0, _height));

    private void Redraw()
    {
        AreasCanvas.Children.Clear();
        double thickness = Math.Max(2, _width / 500.0);
        foreach (var a in _areas)
        {
            var rect = new Rectangle { Width = a.Width, Height = a.Height, Fill = AreaFill, Stroke = AreaStroke, StrokeThickness = thickness };
            Canvas.SetLeft(rect, a.X);
            Canvas.SetTop(rect, a.Y);
            AreasCanvas.Children.Add(rect);
        }

        if (_drag is { } d)
        {
            DragRect.Visibility = Visibility.Visible;
            DragRect.Margin = new Thickness(d.X, d.Y, 0, 0);
            DragRect.Width = d.Width;
            DragRect.Height = d.Height;
        }
        else
        {
            DragRect.Visibility = Visibility.Collapsed;
        }

        ClearButton.IsEnabled = _areas.Count > 0;
        InfoText.Text = _areas.Count switch
        {
            0 => "No areas: people, vehicles and animals are marked anywhere in the picture.",
            1 => "1 area to ignore.",
            Most => $"{Most} areas to ignore (the most there can be).",
            var n => $"{n} areas to ignore.",
        };
        if (_drag is { } small && (small.Width < Smallest * _width || small.Height < Smallest * _height))
            InfoText.Text = "Make the box a little bigger.";
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        _areas.Clear();
        Redraw();
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        Areas = _areas.Select(a => new NormBox((float)(a.X / _width), (float)(a.Y / _height),
            (float)(a.Width / _width), (float)(a.Height / _height))).ToList();
        DialogResult = true;
    }

    private static Brush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }
}
