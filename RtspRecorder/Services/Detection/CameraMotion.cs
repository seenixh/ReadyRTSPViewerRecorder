namespace RtspRecorder.Services.Detection;

/// <summary>
/// Notices when the camera itself turns or zooms: then everything in the picture moves, and a parked car mustn't look
/// like one driving off. Compares the four quarters of the picture with those of a moment ago: a turning camera shifts
/// them all the same way, a zooming one all away from (or towards) the middle. Something driving through, branches in
/// the wind, snow or a light going on don't. Pure functions, on grey pictures.
/// </summary>
internal static class CameraMotion
{
    private const int CoarseStep = 4;
    /// <summary>How alike (−1 to 1) two quarters must be, shifted, to say they show the same.</summary>
    private const double Alike = 0.6;
    /// <summary>All four quarters less alike than this where they are: turned too fast to follow.</summary>
    private const double Unlike = 0.4;
    /// <summary>A quarter with less contrast than this (grey levels) is too plain to say anything: sky, darkness.</summary>
    private const double Plain = 5;

    /// <summary>Whether the camera moved between two grey pictures (of <paramref name="w"/> x <paramref name="h"/> pixels).</summary>
    public static bool Between(byte[] before, byte[] now, int w, int h)
    {
        if (w < 64 || h < 40 || before.Length != now.Length) return false;
        // A slow turn shows in the small picture itself, a faster one in a coarser one with a wider reach
        if (Together(before, now, w, h, reach: 4, step: 2, out _)) return true;
        int cw = w / CoarseStep, ch = h / CoarseStep;
        return Together(Coarser(before, w, cw, ch), Coarser(now, w, cw, ch), cw, ch, reach: Math.Max(4, cw / 6), step: 1, out bool allUnlike) || allUnlike;
    }

    private static bool Together(byte[] a, byte[] b, int w, int h, int reach, int step, out bool allUnlike)
    {
        var shifts = new (int X, int Y)?[4];
        int unlike = 0, plain = 0;
        for (int q = 0; q < 4; q++)
        {
            int x0 = q % 2 * (w / 2), y0 = q / 2 * (h / 2);
            // (the middle of the quarter, so it still lies inside the picture when it's shifted)
            int rx = Math.Min(reach, w / 8), ry = Math.Min(reach, h / 8);
            var area = (X: x0 + rx, Y: y0 + ry, W: w / 2 - 2 * rx, H: h / 2 - 2 * ry);
            if (Contrast(b, w, area, step) < Plain)
            {
                plain++;
                continue;
            }
            double still = Likeness(a, b, w, area, 0, 0, step), best = still;
            (int X, int Y) shift = (0, 0);
            for (int dy = -ry; dy <= ry; dy++)
            {
                for (int dx = -rx; dx <= rx; dx++)
                {
                    double likeness = Likeness(a, b, w, area, dx, dy, step);
                    if (likeness > best + 1e-9) (best, shift) = (likeness, (dx, dy));
                }
            }
            if (still < Unlike) unlike++;
            // Only a shift that really fits better counts (noise makes a tiny difference)
            if (best >= Alike && best - still > 0.01) shifts[q] = shift;
        }
        allUnlike = plain <= 1 && unlike == 4 - plain;

        var moved = shifts.Select((s, q) => (Shift: s, Quarter: q)).Where(s => s.Shift is { } v && v != (0, 0)).ToList();
        if (moved.Count < 3) return false;
        // All the same way (turning) …
        var sum = (X: moved.Sum(m => m.Shift!.Value.X), Y: moved.Sum(m => m.Shift!.Value.Y));
        bool same = moved.All(m => Along(m.Shift!.Value, sum));
        // … or all away from the middle, or all towards it (zooming)
        var outward = moved.Select(m => Math.Sign(m.Shift!.Value.X * (m.Quarter % 2 == 0 ? -1 : 1) * w + m.Shift.Value.Y * (m.Quarter / 2 == 0 ? -1 : 1) * h)).ToList();
        return same || outward.All(o => o > 0) || outward.All(o => o < 0);
    }

    // Within 45 degrees of the direction they go together
    private static bool Along((int X, int Y) shift, (int X, int Y) sum)
    {
        double dot = shift.X * sum.X + shift.Y * sum.Y;
        return dot > 0 && dot * dot * 2 >= (double)(shift.X * shift.X + shift.Y * shift.Y) * (sum.X * sum.X + sum.Y * sum.Y);
    }

    private static double Contrast(byte[] p, int w, (int X, int Y, int W, int H) area, int step)
    {
        double sum = 0, squares = 0;
        int n = 0;
        for (int y = area.Y; y < area.Y + area.H; y += step)
        {
            for (int x = area.X; x < area.X + area.W; x += step)
            {
                double v = p[y * w + x];
                sum += v;
                squares += v * v;
                n++;
            }
        }
        return n == 0 ? 0 : Math.Sqrt(Math.Max(0, squares / n - sum / n * (sum / n)));
    }

    /// <summary>How alike the area now is to the same area before, <paramref name="dx"/>, <paramref name="dy"/> back (their
    /// correlation, which brightness and contrast don't change).</summary>
    private static double Likeness(byte[] before, byte[] now, int w, (int X, int Y, int W, int H) area, int dx, int dy, int step)
    {
        long n = 0, sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        for (int y = area.Y; y < area.Y + area.H; y += step)
        {
            int row = y * w, from = (y - dy) * w - dx;
            for (int x = area.X; x < area.X + area.W; x += step)
            {
                int a = before[from + x], b = now[row + x];
                sa += a;
                sb += b;
                saa += a * a;
                sbb += b * b;
                sab += a * b;
                n++;
            }
        }
        if (n == 0) return 0;
        double va = saa - (double)sa * sa / n, vb = sbb - (double)sb * sb / n;
        return va <= 0 || vb <= 0 ? 0 : (sab - (double)sa * sb / n) / Math.Sqrt(va * vb);
    }

    private static byte[] Coarser(byte[] p, int w, int cw, int ch)
    {
        var small = new byte[cw * ch];
        for (int y = 0; y < ch; y++)
        {
            for (int x = 0; x < cw; x++)
            {
                int sum = 0;
                for (int dy = 0; dy < CoarseStep; dy++)
                    for (int dx = 0; dx < CoarseStep; dx++) sum += p[(y * CoarseStep + dy) * w + x * CoarseStep + dx];
                small[y * cw + x] = (byte)(sum / (CoarseStep * CoarseStep));
            }
        }
        return small;
    }
}
