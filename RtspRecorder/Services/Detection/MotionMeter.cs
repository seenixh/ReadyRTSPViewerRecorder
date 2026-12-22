namespace RtspRecorder.Services.Detection;

/// <summary>
/// Measures how much the picture changes inside a box compared with a moment ago. A car driving changes the
/// pixels under its box; a parked car doesn't, however much the detector's box around it jitters.
/// </summary>
public sealed class MotionMeter
{
    /// <summary>Compare with the frame this many analysed frames back (about two thirds of a second at 3 per second).</summary>
    private readonly int _lookBack;
    private const int Step = 4; // work on a grey picture a quarter of the size

    private readonly Queue<byte[]> _history = new();
    private byte[]? _current;
    private byte[]? _previous;
    private int _width, _height;
    private int _threshold = 18;
    private readonly bool _cameraMoves;

    /// <param name="cameraMoves">The camera can pan, tilt or zoom: watch for that too (<see cref="CameraMoving"/>).</param>
    public MotionMeter(double framesPerSecond, bool cameraMoves = false)
    {
        _cameraMoves = cameraMoves;
        _lookBack = Math.Max(1, (int)Math.Round(framesPerSecond * 0.67));
    }

    /// <summary>The camera itself is turning or zooming (or did a moment ago); never for one that can't.</summary>
    public bool CameraMoving { get; private set; }

    /// <summary>Takes the next frame (BGR, <paramref name="width"/> x <paramref name="height"/>).</summary>
    public void Push(ReadOnlySpan<byte> bgr, int width, int height)
    {
        int w = width / Step, h = height / Step;
        if (w != _width || h != _height)
        {
            _history.Clear();
            _width = w;
            _height = h;
        }

        var gray = new byte[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                // Average a 2x2 sample of the 4x4 block (less noise than one pixel).
                int sum = 0;
                for (int dy = 0; dy < Step; dy += 2)
                {
                    int row = ((y * Step + dy) * width + x * Step) * 3;
                    for (int dx = 0; dx < Step; dx += 2)
                    {
                        int p = row + dx * 3;
                        sum += bgr[p] + 2 * bgr[p + 1] + bgr[p + 2];
                    }
                }
                gray[y * w + x] = (byte)(sum / 16);
            }
        }

        _history.Enqueue(gray);
        while (_history.Count > _lookBack + 1) _history.Dequeue();
        _current = gray;
        _previous = _history.Count > _lookBack ? _history.Peek() : null;
        _threshold = _previous == null ? 18 : AdaptiveThreshold(_current, _previous);
        CameraMoving = _cameraMoves && _previous != null && CameraMotion.Between(_previous, _current, w, h);
    }

    /// <summary>Share of the box's pixels (0..1) that changed noticeably since a moment ago; 0 until there's history.</summary>
    public float MotionIn(NormBox box)
    {
        if (_current == null || _previous == null) return 0;
        int x0 = Math.Clamp((int)(box.X * _width), 0, _width - 1), x1 = Math.Clamp((int)Math.Ceiling(box.Right * _width), x0 + 1, _width);
        int y0 = Math.Clamp((int)(box.Y * _height), 0, _height - 1), y1 = Math.Clamp((int)Math.Ceiling(box.Bottom * _height), y0 + 1, _height);
        int changed = 0, total = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * _width;
            for (int x = x0; x < x1; x++, total++)
                if (Math.Abs(_current[row + x] - _previous[row + x]) > _threshold) changed++;
        }
        return total == 0 ? 0 : (float)changed / total;
    }

    /// <summary>
    /// Above the picture's usual noise: 3x the median change over the whole frame (night pictures and
    /// exposure changes are noisier), at least 14 grey levels.
    /// </summary>
    private static int AdaptiveThreshold(byte[] a, byte[] b)
    {
        Span<int> histogram = stackalloc int[256];
        for (int i = 0; i < a.Length; i += 3) histogram[Math.Abs(a[i] - b[i])]++;
        int half = (a.Length / 3) / 2, seen = 0, median = 0;
        for (int v = 0; v < 256; v++)
        {
            seen += histogram[v];
            if (seen >= half)
            {
                median = v;
                break;
            }
        }
        return Math.Clamp(median * 3, 14, 60);
    }
}
