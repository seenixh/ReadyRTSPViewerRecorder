using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RtspRecorder.Services;

/// <summary>
/// Bringing a window in front of other programs. Windows normally blocks this ("focus stealing" protection),
/// which would leave the viewer opened by the shortcut hidden behind the program you're using. Briefly sharing
/// input state with the program in front is the standard way to be allowed to come forward when the user asked
/// for it (shortcut, tray icon).
/// </summary>
public static class WindowActivation
{
    public static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            window.Activate();
            return;
        }

        var foreground = GetForegroundWindow();
        uint foregroundThread = GetWindowThreadProcessId(foreground, out _);
        uint thisThread = GetCurrentThreadId();
        bool attached = foregroundThread != 0 && foregroundThread != thisThread &&
                        AttachThreadInput(thisThread, foregroundThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            window.Activate();
        }
        finally
        {
            if (attached) AttachThreadInput(thisThread, foregroundThread, false);
        }
    }

    /// <summary>True if the window (or a window it owns, like the video overlay) is the one in front.</summary>
    public static bool IsInFront(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var foreground = GetForegroundWindow();
        return hwnd != IntPtr.Zero && foreground != IntPtr.Zero &&
               (foreground == hwnd || GetWindow(foreground, GW_OWNER) == hwnd);
    }

    /// <summary>
    /// Stops a window from taking activation when clicked (used for the video overlays, so clicking or dragging on
    /// the picture leaves the keyboard with the window underneath). Does nothing before the window has a handle.
    /// </summary>
    public static void PreventActivation(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        const int GWL_EXSTYLE = -20;
        const long WS_EX_NOACTIVATE = 0x08000000;
        long style = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        if ((style & WS_EX_NOACTIVATE) == 0) SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(style | WS_EX_NOACTIVATE));
    }

    /// <summary>True if <paramref name="upper"/> is above <paramref name="lower"/> (both shown).</summary>
    public static bool IsAbove(Window upper, Window lower)
    {
        var top = new WindowInteropHelper(upper).Handle;
        var bottom = new WindowInteropHelper(lower).Handle;
        if (top == IntPtr.Zero || bottom == IntPtr.Zero) return false;
        for (var h = GetWindow(top, GW_HWNDNEXT); h != IntPtr.Zero; h = GetWindow(h, GW_HWNDNEXT))
            if (h == bottom) return true;
        return false;
    }

    /// <summary>
    /// Puts <paramref name="windows"/> straight under <paramref name="target"/>, in the order given (the last one
    /// ends up just under it), without activating anything or touching other programs' windows.
    /// </summary>
    public static void PutBelow(Window target, params Window[] windows)
    {
        var after = new WindowInteropHelper(target).Handle;
        if (after == IntPtr.Zero) return;
        foreach (var w in windows)
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, after, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
    }

    /// <summary>
    /// For a window that came back by itself after an update (shown without activating it, minimized or not): keeps
    /// the focus with the window that had it. The video view gives its window the focus as it loads, which Windows
    /// allows at times (updates go in when the PC isn't in use). For the first seconds the focus is handed back, unless
    /// you click one of the app's windows or switch to another program; a window that isn't minimized stays just behind.
    /// <paramref name="front"/> is <see cref="Foreground"/> from before the window was shown (it can take the focus
    /// as it's shown).
    /// </summary>
    public static void KeepFocusElsewhere(Window window, IntPtr front, TimeSpan forHowLong)
    {
        if (front == IntPtr.Zero || !IsWindow(front) || !IsWindowVisible(front)) return;
        GetWindowThreadProcessId(front, out uint frontProcess);
        if (frontProcess == (uint)Environment.ProcessId) return;

        var started = DateTime.UtcNow;
        bool clicked = false;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        void OnInput(object? sender, System.Windows.Input.PreProcessInputEventArgs e)
        {
            if (e.StagingItem.Input.RoutedEvent == System.Windows.Input.Mouse.PreviewMouseDownEvent) clicked = true;
        }
        void Stop(string why)
        {
            timer.Stop();
            System.Windows.Input.InputManager.Current.PreProcessInput -= OnInput;
            if (Updater.SeparateCopy) AppLog.Write("Test: focus guard ended (" + why + ").");
        }
        System.Windows.Input.InputManager.Current.PreProcessInput += OnInput;
        timer.Tick += (_, _) =>
        {
            if (clicked) { Stop("a window of the app was clicked"); return; }
            if (DateTime.UtcNow - started > forHowLong) { Stop("time's up"); return; }
            if (!IsWindow(front) || !IsWindowVisible(front)) { Stop("the window in front closed"); return; }
            if (!HandBack()) Stop("another program came forward");
        };

        // False once a window of another program is in front.
        bool HandBack()
        {
            var now = GetForegroundWindow();
            if (now != front && now != IntPtr.Zero)
            {
                GetWindowThreadProcessId(now, out uint nowProcess);
                if (nowProcess != (uint)Environment.ProcessId) return false;
                bool back = SetForegroundWindow(front);
                if (Updater.SeparateCopy) AppLog.Write($"Test: a window of the app took the focus; handed back: {back}.");
            }
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && window.WindowState != WindowState.Minimized
                && (GetWindowLongPtr(front, -20).ToInt64() & 0x8) == 0) // (not behind a window that's always on top)
                SetWindowPos(hwnd, front, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE);
            return true;
        }

        HandBack();
        timer.Start();
    }

    /// <summary>The window in front (of any program).</summary>
    public static IntPtr Foreground() => GetForegroundWindow();

    private const uint GW_HWNDNEXT = 2;
    private const uint GW_OWNER = 4;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr value);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
