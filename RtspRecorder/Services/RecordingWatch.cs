namespace RtspRecorder.Services;

/// <summary>
/// Tells when a recording that's meant to be running isn't: nothing has been added to its file for a minute, whatever
/// the reason (the camera is gone or never answered, the picture froze, the drive is full). Asked every second, with
/// how large the file is. Shorter gaps, such as one lost connection, don't count.
/// </summary>
public sealed class RecordingWatch
{
    public enum Change { None, Stopped, Back }

    /// <summary>How long nothing may be recorded before it counts as stopped.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(1);

    /// <summary>A file smaller than this has no video in it yet, only its header (each new try to connect can leave one).</summary>
    private const long HeaderOnly = 16 * 1024;

    private long _lastCheck, _waitingFrom;
    private string? _file;
    private long _size;

    /// <summary>Nothing is being recorded, though it should be.</summary>
    public bool Down { get; private set; }

    /// <summary>When something was last recorded (or, before anything was, when the recording was started).</summary>
    public DateTime Since { get; private set; }

    /// <summary>The checks themselves stopped for this long before the last one: most likely the PC was asleep.</summary>
    public TimeSpan? Paused { get; private set; }

    /// <param name="now">Milliseconds since the PC started, sleep included (Environment.TickCount64: no clock change upsets it).</param>
    public void Start(long now, DateTime clock)
    {
        _lastCheck = _waitingFrom = now;
        _file = null;
        _size = 0;
        Down = false;
        Since = clock;
        Paused = null;
    }

    /// <summary>What has changed since the last check. After <see cref="Change.Back"/>, <see cref="Since"/> is now.</summary>
    public Change Check(long now, DateTime clock, string? file, long size)
    {
        var gap = TimeSpan.FromMilliseconds(now - _lastCheck);
        _lastCheck = now;
        Paused = gap >= Patience ? gap : null;

        if (file != null && size >= HeaderOnly && (file != _file || size > _size))
        {
            _file = file;
            _size = size;
            _waitingFrom = now;
            Since = clock;
            if (!Down) return Change.None;
            Down = false;
            return Change.Back;
        }

        if (Paused != null) _waitingFrom = now; // just woken: the camera gets its minute to come back
        if (Down || now - _waitingFrom < Patience.TotalMilliseconds) return Change.None;
        Down = true;
        return Change.Stopped;
    }
}
