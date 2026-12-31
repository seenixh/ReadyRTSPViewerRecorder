using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace RtspRecorder;

/// <summary>
/// The X in a text box (Windows' own look has one) takes the focus when it's clicked, so to the app the box was left:
/// boxes that are checked and saved on leaving put their old value back (a port, say), and what's typed next went
/// nowhere. With this, going to its own X isn't leaving the box, and after the click the box has the focus again.
/// </summary>
internal static class ClearButtons
{
    /// <summary>For every text box in the app. Once, before the first window.</summary>
    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.LostFocusEvent, new RoutedEventHandler(OnLostFocus));
        EventManager.RegisterClassHandler(typeof(TextBox), ButtonBase.ClickEvent, new RoutedEventHandler(OnClick));
    }

    // (this is called before the box's own handlers, which don't get an event that's handled)
    private static void OnLostFocus(object sender, RoutedEventArgs e)
    {
        if (((TextBox)sender).IsKeyboardFocusWithin) e.Handled = true;
    }

    // (the box is emptied right after this; a scroll bar's arrows are buttons too, but of another kind)
    private static void OnClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is Button) ((TextBox)sender).Focus();
    }
}
