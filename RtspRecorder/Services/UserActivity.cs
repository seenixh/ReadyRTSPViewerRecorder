using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RtspRecorder.Services;

/// <summary>Whether someone is using the PC or the app (for installing updates at a quiet moment).</summary>
internal static class UserActivity
{
    /// <summary>A message box or dialog is open (it disables the window it belongs to).</summary>
    public static bool AnyWindowBlocked()
    {
        foreach (Window window in Application.Current.Windows)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero && window.IsVisible && !IsWindowEnabled(hwnd)) return true;
        }
        return false;
    }

    /// <summary>How long since the last key press or mouse move (anywhere on the PC).</summary>
    public static TimeSpan IdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr hWnd);
}
