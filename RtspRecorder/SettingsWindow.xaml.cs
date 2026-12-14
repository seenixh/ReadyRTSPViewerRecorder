using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace RtspRecorder;

/// <summary>
/// The Settings page in a window of its own. The page itself (its controls and what they do) stays the main window's:
/// it's only moved here, and moved back when this window closes.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly MainWindow _main;

    /// <summary>Closed by the main window (putting the page back, or the app exiting): nothing more to do.</summary>
    internal bool ClosedByApp { get; set; }

    internal SettingsWindow(MainWindow main)
    {
        InitializeComponent();
        _main = main;
    }

    internal void Hold(FrameworkElement page) => Host.Child = page;

    internal void Release() => Host.Child = null;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel && !ClosedByApp) _main.SettingsWindowClosing();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_main.HandleSettingsKey(e))
        {
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }
}
