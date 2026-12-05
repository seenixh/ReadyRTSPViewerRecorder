using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace RtspRecorder.Services;

/// <summary>Reading, showing and matching keyboard shortcuts such as "Ctrl+Shift+V".</summary>
public static class Shortcut
{
    public const string DefaultViewer = "Ctrl+Shift+V";
    public const string DefaultFullscreenViewer = "Ctrl+Shift+F";

    public static KeyGesture? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return new KeyGestureConverter().ConvertFromInvariantString(text) as KeyGesture;
        }
        catch
        {
            return null;
        }
    }

    public static string ToText(KeyGesture gesture) => gesture.GetDisplayStringForCulture(CultureInfo.InvariantCulture);

    public static bool Matches(KeyGesture? gesture, KeyEventArgs e)
    {
        if (gesture == null) return false;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        return key == gesture.Key && Keyboard.Modifiers == gesture.Modifiers;
    }
}

/// <summary>
/// A system-wide shortcut: Windows delivers it to this app even while it is minimized, hidden in the tray, or
/// another program is in front. While registered, other programs don't receive that key combination.
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    private readonly HwndSource _source;
    private readonly int _id;
    private bool _registered;

    /// <param name="id">Tells this app's shortcuts apart (each needs its own).</param>
    public GlobalHotkey(Window window, int id)
    {
        _id = id;
        var handle = new WindowInteropHelper(window).EnsureHandle();
        _source = HwndSource.FromHwnd(handle) ?? throw new InvalidOperationException("No window handle.");
        _source.AddHook(WndProc);
    }

    public event Action? Pressed;

    public bool IsRegistered => _registered;

    /// <summary>Registers the shortcut, replacing any previous one. Returns false if Windows refused (in use).</summary>
    public bool Register(KeyGesture? gesture)
    {
        Unregister();
        if (gesture == null) return false;

        uint modifiers = MOD_NOREPEAT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Alt)) modifiers |= MOD_ALT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Control)) modifiers |= MOD_CONTROL;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Shift)) modifiers |= MOD_SHIFT;
        if (gesture.Modifiers.HasFlag(ModifierKeys.Windows)) modifiers |= MOD_WIN;

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(gesture.Key);
        _registered = RegisterHotKey(_source.Handle, _id, modifiers, virtualKey);
        return _registered;
    }

    public void Unregister()
    {
        if (!_registered) return;
        UnregisterHotKey(_source.Handle, _id);
        _registered = false;
    }

    public void Dispose()
    {
        Unregister();
        _source.RemoveHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == _id)
        {
            handled = true;
            Pressed?.Invoke();
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
