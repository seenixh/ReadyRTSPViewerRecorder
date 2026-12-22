using System.Runtime.InteropServices;

namespace RtspRecorder.Services;

/// <summary>
/// Asks Windows not to put the PC to sleep by itself while a recording is running (the screen still turns off as set).
/// Closing the lid, choosing Sleep or a nearly empty battery still put it to sleep. Windows lists the request, with its
/// reason, under "powercfg /requests", and drops it when the app ends, even if it crashes.
/// </summary>
public sealed class KeepAwake : IDisposable
{
    private const int SystemRequired = 1;
    private readonly string _reason;
    private IntPtr _request;
    private bool _on;

    public KeepAwake(string reason) => _reason = reason;

    /// <summary>Keeps the PC awake while true. False from <see cref="Set"/>: Windows wouldn't.</summary>
    public bool Set(bool on)
    {
        if (on == _on) return true;
        if (on && _request == IntPtr.Zero && !Create()) return false;
        bool done = on ? PowerSetRequest(_request, SystemRequired) : PowerClearRequest(_request, SystemRequired);
        if (done) _on = on;
        return done;
    }

    private bool Create()
    {
        var text = Marshal.StringToHGlobalUni(_reason);
        try
        {
            var reason = new ReasonContext { Version = 0, Flags = 1 /* a plain text */, Text = text };
            var handle = PowerCreateRequest(ref reason);
            if (handle == IntPtr.Zero || handle == new IntPtr(-1)) return false;
            _request = handle;
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(text);
        }
    }

    public void Dispose()
    {
        Set(false);
        if (_request != IntPtr.Zero) CloseHandle(_request);
        _request = IntPtr.Zero;
    }

    /// <summary>REASON_CONTEXT; the unused part of its union is there so its size is right.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public IntPtr Text;
        private readonly IntPtr _unused1;
        private readonly IntPtr _unused2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(IntPtr request, int type);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
