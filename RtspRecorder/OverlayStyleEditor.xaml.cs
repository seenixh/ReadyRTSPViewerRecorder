using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using RtspRecorder.Services;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace RtspRecorder;

/// <summary>Position, alignment, font, size and colors of one overlay block.</summary>
public partial class OverlayStyleEditor : UserControl
{
    public OverlayStyleEditor()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (FontCombo.ItemsSource != null) return;
            var families = FontCatalog.Families.ToList();
            // Keep a saved font that isn't installed (any more) selectable, rather than showing nothing.
            if (DataContext is OverlayItem item && !families.Contains(item.FontFamily, StringComparer.OrdinalIgnoreCase))
                families.Insert(0, item.FontFamily);
            FontCombo.ItemsSource = families;
        };
    }

    private void ResetPlace_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is OverlayItem item) item.ResetPlace();
    }

    private void TextColor_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is OverlayItem item && PickColor(item.Color) is { } color) item.Color = color;
    }

    private void OutlineColor_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is OverlayItem item && PickColor(item.OutlineColor) is { } color) item.OutlineColor = color;
    }

    private void BackgroundColor_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is OverlayItem item && PickColor(item.BackgroundColor) is { } color) item.BackgroundColor = color;
    }

    /// <summary>Opens the Windows color picker. Returns "#RRGGBB", or null if cancelled.</summary>
    private string? PickColor(string current)
    {
        using var dialog = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            AnyColor = true,
        };
        try
        {
            dialog.Color = System.Drawing.ColorTranslator.FromHtml(current);
        }
        catch
        {
            // Unreadable color: start from the dialog's default.
        }

        var owner = Window.GetWindow(this);
        var handle = owner != null ? new WindowInteropHelper(owner).Handle : IntPtr.Zero;
        var result = handle != IntPtr.Zero ? dialog.ShowDialog(new Win32Owner(handle)) : dialog.ShowDialog();
        if (result != System.Windows.Forms.DialogResult.OK) return null;
        var c = dialog.Color;
        return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
    }

    private sealed class Win32Owner(IntPtr handle) : System.Windows.Forms.IWin32Window
    {
        public IntPtr Handle { get; } = handle;
    }
}

/// <summary>"#RRGGBB" → brush, for the color swatches.</summary>
public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        try
        {
            return new SolidColorBrush((Color)ColorConverter.ConvertFromString(value as string ?? "#000000"));
        }
        catch
        {
            return System.Windows.Media.Brushes.Transparent;
        }
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
