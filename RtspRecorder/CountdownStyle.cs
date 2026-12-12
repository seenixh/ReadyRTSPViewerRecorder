namespace RtspRecorder;

/// <summary>The next-file countdown's colors (main window and viewer).</summary>
internal static class CountdownStyle
{
    private static readonly System.Windows.Media.Brush CountdownYellow = Frozen(System.Windows.Media.Color.FromRgb(0xFF, 0xD3, 0x35));
    private static readonly System.Windows.Media.Brush CountdownRed = Frozen(System.Windows.Media.Color.FromRgb(0xE8, 0x11, 0x23));
    private static readonly System.Windows.Media.Brush CountdownDarkText = Frozen(System.Windows.Media.Color.FromRgb(0x1A, 0x1A, 0x1A));

    private static System.Windows.Media.Brush Frozen(System.Windows.Media.Color color)
    {
        var brush = new System.Windows.Media.SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Colors the next-file countdown: yellow from 80 % through the file, red from 90 %.</summary>
    internal static void Apply(System.Windows.Controls.Border badge, System.Windows.Controls.TextBlock[] texts,
        double progress, System.Windows.Media.Brush normalText, System.Windows.Media.Brush normalBorder)
    {
        var (background, foreground, border) = progress switch
        {
            >= 0.9 => (CountdownRed, System.Windows.Media.Brushes.White, CountdownRed),
            >= 0.8 => (CountdownYellow, CountdownDarkText, CountdownYellow),
            _ => ((System.Windows.Media.Brush)System.Windows.Media.Brushes.Transparent, normalText, normalBorder),
        };
        badge.Background = background;
        badge.BorderBrush = border;
        foreach (var text in texts) text.Foreground = foreground;
    }
}
