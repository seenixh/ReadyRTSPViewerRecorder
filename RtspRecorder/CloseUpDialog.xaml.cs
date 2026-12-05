using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using RtspRecorder.Services.Detection;
using Point = System.Windows.Point;

namespace RtspRecorder;

/// <summary>
/// Lets the user drag a box over a picture from the camera: the part of the picture detection also looks at in full
/// detail (<see cref="DetectionOptions.CloseUp"/>).
/// </summary>
public partial class CloseUpDialog : Window
{
    /// <summary>Smallest box, as a share of the picture's width and height (a few pixels would see nothing).</summary>
    private const double Smallest = 0.05;

    private readonly int _width, _height;
    private Point? _anchor;
    private Rect? _area;     // in picture pixels
    private Rect? _before;   // the box before the current drag

    public CloseUpDialog(BitmapSource picture, NormBox? current)
    {
        InitializeComponent();
        _width = picture.PixelWidth;
        _height = picture.PixelHeight;
        PictureImage.Source = picture;
        // The grid works in picture pixels; the Viewbox scales it to the window.
        PictureGrid.Width = _width;
        PictureGrid.Height = _height;
        AreaRect.StrokeThickness = Math.Max(2, _width / 400.0);
        if (current is { } a) _area = Clamp(new Rect(a.X * _width, a.Y * _height, a.W * _width, a.H * _height));
        Redraw();
    }

    /// <summary>The chosen box as shares of the picture.</summary>
    public NormBox? Area { get; private set; }

    private void Picture_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _before = _area;
        _anchor = Inside(e.GetPosition(PictureGrid));
        PictureGrid.CaptureMouse();
        e.Handled = true;
    }

    private void Picture_MouseMove(object sender, MouseEventArgs e)
    {
        if (_anchor is not { } anchor || !PictureGrid.IsMouseCaptured) return;
        _area = new Rect(anchor, Inside(e.GetPosition(PictureGrid)));
        Redraw();
    }

    private void Picture_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_anchor == null) return;
        PictureGrid.ReleaseMouseCapture();
    }

    private void Picture_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_anchor == null) return;
        _anchor = null;
        // A click (or a box too small to be useful) keeps the box there was.
        if (_area is not { } a || a.Width < Smallest * _width || a.Height < Smallest * _height) _area = _before;
        Redraw();
    }

    private Point Inside(Point p) => new(Math.Clamp(p.X, 0, _width), Math.Clamp(p.Y, 0, _height));

    private Rect Clamp(Rect r)
    {
        r.Intersect(new Rect(0, 0, _width, _height));
        return r.IsEmpty ? new Rect(0, 0, _width, _height) : r;
    }

    private void Redraw()
    {
        var whole = new RectangleGeometry(new Rect(0, 0, _width, _height));
        if (_area is not { } a || a.Width < 1 || a.Height < 1)
        {
            AreaRect.Visibility = Visibility.Collapsed;
            Shade.Data = null;
            InfoText.Text = "No box yet.";
            OkButton.IsEnabled = false;
            return;
        }

        AreaRect.Visibility = Visibility.Visible;
        AreaRect.Margin = new Thickness(a.X, a.Y, 0, 0);
        AreaRect.Width = a.Width;
        AreaRect.Height = a.Height;
        Shade.Data = new CombinedGeometry(GeometryCombineMode.Exclude, whole, new RectangleGeometry(a));

        bool usable = a.Width >= Smallest * _width && a.Height >= Smallest * _height;
        OkButton.IsEnabled = usable && _anchor == null;
        var closeUp = FrameReader.CloseUp.For(ToShares(a), _width, _height);
        if (!usable || closeUp == null)
        {
            InfoText.Text = "Make the box a little bigger.";
            return;
        }
        int detail = (int)Math.Round(100.0 * closeUp.OutWidth / closeUp.Width);
        InfoText.Text = $"{closeUp.Width} × {closeUp.Height} pixels of {_width} × {_height}. " + (detail >= 99
            ? "It's looked at in full detail."
            : $"It's looked at in {detail} % detail (up to {ObjectDetector.InputSize} × {ObjectDetector.InputSize} pixels is full detail; a smaller box gives more).");
    }

    private NormBox ToShares(Rect a) =>
        new((float)(a.X / _width), (float)(a.Y / _height), (float)(a.Width / _width), (float)(a.Height / _height));

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        if (_area is not { } a) return;
        Area = ToShares(a);
        DialogResult = true;
    }
}
