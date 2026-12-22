namespace RtspRecorder.Services;

/// <summary>
/// When the clocks go back (the end of daylight saving time), the hour before happens again on the clock: a recording
/// named after the time could get the name of one made an hour earlier, which FFmpeg would overwrite. This finds that
/// second time round, so recordings made in it can have names of their own. All times here are UTC.
/// </summary>
public static class ClockChange
{
    private static readonly TimeSpan Step = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan LongestChange = TimeSpan.FromHours(3);

    /// <summary>
    /// The stretch around <paramref name="utc"/> whose clock times already happened once: from when the clocks went
    /// back until they are past where they were. Null at any other time.
    /// </summary>
    public static (DateTime Start, DateTime End)? RepeatAt(DateTime utc, TimeZoneInfo zone)
    {
        for (var later = utc; later > utc - LongestChange; later -= Step)
        {
            var back = zone.GetUtcOffset(later - Step) - zone.GetUtcOffset(later);
            if (back <= TimeSpan.Zero) continue;
            var start = Moment(later - Step, later, zone);
            return utc >= start && utc < start + back ? (start, start + back) : null;
        }
        return null;
    }

    /// <summary>When, between two times, the clocks change (to the second).</summary>
    private static DateTime Moment(DateTime before, DateTime after, TimeZoneInfo zone)
    {
        var old = zone.GetUtcOffset(before);
        while (after - before > TimeSpan.FromMilliseconds(1))
        {
            var middle = before + (after - before) / 2;
            if (zone.GetUtcOffset(middle) == old) before = middle;
            else after = middle;
        }
        return new DateTime((after.Ticks + TimeSpan.TicksPerSecond / 2) / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, DateTimeKind.Utc);
    }
}
