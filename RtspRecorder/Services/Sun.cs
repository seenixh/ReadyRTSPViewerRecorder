namespace RtspRecorder.Services;

/// <summary>The parts of the day, by how high the sun is (in the order they come from midnight).</summary>
public enum SunPhase
{
    Night,
    AstronomicalDawn,
    NauticalDawn,
    CivilDawn,
    Day,
    CivilTwilight,
    NauticalTwilight,
    AstronomicalTwilight,
}

/// <summary>When each part of one day starts at a place (UTC; null when the sun doesn't get there that day).</summary>
public sealed record SunTimes(
    DateTime? AstronomicalDawn,
    DateTime? NauticalDawn,
    DateTime? CivilDawn,
    DateTime? Sunrise,
    DateTime? Sunset,
    DateTime? NauticalTwilight,
    DateTime? AstronomicalTwilight,
    DateTime? Night,
    TimeSpan Daylight);

/// <summary>
/// Where the sun is and when it rises, sets and passes the twilight heights, worked out here (no internet) with
/// the NOAA solar calculator's formulas: within a minute of published times away from the polar regions.
/// </summary>
public static class Sun
{
    /// <summary>Sunrise and sunset: the top of the sun at the horizon, with the air bending its light.</summary>
    public const double HorizonElevation = -0.833;
    public const double CivilElevation = -6;
    public const double NauticalElevation = -12;
    public const double AstronomicalElevation = -18;

    private static readonly object CacheLock = new();
    private static (DateOnly Date, string Zone, double Latitude, double Longitude)? _cachedFor;
    private static SunTimes? _cached;

    public static string Name(SunPhase phase) => phase switch
    {
        SunPhase.AstronomicalDawn => "Astronomical dawn",
        SunPhase.NauticalDawn => "Nautical dawn",
        SunPhase.CivilDawn => "Civil dawn",
        SunPhase.Day => "Day",
        SunPhase.CivilTwilight => "Civil twilight",
        SunPhase.NauticalTwilight => "Nautical twilight",
        SunPhase.AstronomicalTwilight => "Astronomical twilight",
        _ => "Night",
    };

    /// <summary>The part of the day it is at a moment.</summary>
    public static SunPhase PhaseAt(DateTime utc, double latitude, double longitude)
    {
        double elevation = Elevation(utc, latitude, longitude, out bool morning);
        if (elevation >= HorizonElevation) return SunPhase.Day;
        if (elevation >= CivilElevation) return morning ? SunPhase.CivilDawn : SunPhase.CivilTwilight;
        if (elevation >= NauticalElevation) return morning ? SunPhase.NauticalDawn : SunPhase.NauticalTwilight;
        if (elevation >= AstronomicalElevation) return morning ? SunPhase.AstronomicalDawn : SunPhase.AstronomicalTwilight;
        return SunPhase.Night;
    }

    /// <summary>The times for a date of the calendar in <paramref name="zone"/> (remembered for the last one asked).</summary>
    public static SunTimes TimesOn(DateOnly date, TimeZoneInfo zone, double latitude, double longitude)
    {
        var key = (date, zone.Id, latitude, longitude);
        lock (CacheLock)
            if (_cachedFor == key && _cached != null) return _cached;

        // The day from midnight to midnight there (23 or 25 hours when the clocks change)
        var start = MidnightUtc(date, zone);
        var end = MidnightUtc(date.AddDays(1), zone);
        double[] heights = [AstronomicalElevation, NauticalElevation, CivilElevation, HorizonElevation];
        var rising = new DateTime?[heights.Length];
        var setting = new DateTime?[heights.Length];

        // Through the day in 10-minute steps; where the sun passes a height, the moment is found within a second.
        var step = TimeSpan.FromMinutes(10);
        var before = start;
        double beforeElevation = Elevation(start, latitude, longitude, out _);
        while (before < end)
        {
            var after = before + step < end ? before + step : end;
            double afterElevation = Elevation(after, latitude, longitude, out _);
            for (int i = 0; i < heights.Length; i++)
            {
                double h = heights[i];
                if (beforeElevation < h && afterElevation >= h) rising[i] ??= Crossing(before, after, h, latitude, longitude);
                else if (beforeElevation >= h && afterElevation < h) setting[i] ??= Crossing(before, after, h, latitude, longitude);
            }
            before = after;
            beforeElevation = afterElevation;
        }

        TimeSpan daylight;
        var (sunrise, sunset) = (rising[3], setting[3]);
        if (sunrise is { } up && sunset is { } down)
            daylight = down > up ? down - up : (down - start) + (end - up);
        else if (sunrise is { } upOnly) daylight = end - upOnly;
        else if (sunset is { } downOnly) daylight = downOnly - start;
        else daylight = Elevation(start + (end - start) / 2, latitude, longitude, out _) >= HorizonElevation ? end - start : TimeSpan.Zero;

        var times = new SunTimes(rising[0], rising[1], rising[2], sunrise, sunset, setting[2], setting[1], setting[0], daylight);
        lock (CacheLock)
        {
            _cachedFor = key;
            _cached = times;
        }
        return times;
    }

    /// <summary>When the day starts there: midnight, or just after where the clocks skip midnight (going forward).</summary>
    private static DateTime MidnightUtc(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue);
        for (int i = 0; i < 8 && zone.IsInvalidTime(local); i++) local = local.AddMinutes(15);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>The moment between <paramref name="a"/> and <paramref name="b"/> when the sun is at <paramref name="height"/>.</summary>
    private static DateTime Crossing(DateTime a, DateTime b, double height, double latitude, double longitude)
    {
        double aAbove = Elevation(a, latitude, longitude, out _) - height;
        for (int i = 0; i < 14; i++) // 10 minutes halved 14 times: well under a second
        {
            var middle = a + (b - a) / 2;
            double middleAbove = Elevation(middle, latitude, longitude, out _) - height;
            if (middleAbove != 0 && Math.Sign(middleAbove) == Math.Sign(aAbove))
            {
                a = middle;
                aAbove = middleAbove;
            }
            else
            {
                b = middle;
            }
        }
        return a + (b - a) / 2;
    }

    /// <summary>
    /// The sun's height above the horizon in degrees (its centre, without the air's bending), and whether it's
    /// before noon there (the sun still rising).
    /// </summary>
    public static double Elevation(DateTime utc, double latitude, double longitude, out bool morning)
    {
        double julianDay = utc.ToOADate() + 2415018.5;
        double t = (julianDay - 2451545.0) / 36525.0; // Julian centuries since 2000
        double meanLongitude = Mod(280.46646 + t * (36000.76983 + t * 0.0003032), 360);
        double meanAnomaly = 357.52911 + t * (35999.05029 - 0.0001537 * t);
        double eccentricity = 0.016708634 - t * (0.000042037 + 0.0000001267 * t);
        double center = Sin(meanAnomaly) * (1.914602 - t * (0.004817 + 0.000014 * t))
                        + Sin(2 * meanAnomaly) * (0.019993 - 0.000101 * t)
                        + Sin(3 * meanAnomaly) * 0.000289;
        double omega = 125.04 - 1934.136 * t;
        double apparentLongitude = meanLongitude + center - 0.00569 - 0.00478 * Sin(omega);
        double meanObliquity = 23 + (26 + (21.448 - t * (46.815 + t * (0.00059 - t * 0.001813))) / 60) / 60;
        double obliquity = meanObliquity + 0.00256 * Cos(omega);
        double declination = Degrees(Math.Asin(Sin(obliquity) * Sin(apparentLongitude)));

        double y = Math.Pow(Math.Tan(Radians(obliquity / 2)), 2);
        double equationOfTime = 4 * Degrees(
            y * Sin(2 * meanLongitude)
            - 2 * eccentricity * Sin(meanAnomaly)
            + 4 * eccentricity * y * Sin(meanAnomaly) * Cos(2 * meanLongitude)
            - 0.5 * y * y * Sin(4 * meanLongitude)
            - 1.25 * eccentricity * eccentricity * Sin(2 * meanAnomaly)); // minutes

        double trueSolarMinutes = Mod(utc.TimeOfDay.TotalMinutes + equationOfTime + 4 * longitude, 1440);
        double hourAngle = trueSolarMinutes / 4 - 180; // degrees; below 0 before noon
        morning = hourAngle < 0;

        double cosZenith = Sin(latitude) * Sin(declination) + Cos(latitude) * Cos(declination) * Cos(hourAngle);
        return 90 - Degrees(Math.Acos(Math.Clamp(cosZenith, -1, 1)));
    }

    private static double Sin(double degrees) => Math.Sin(Radians(degrees));
    private static double Cos(double degrees) => Math.Cos(Radians(degrees));
    private static double Radians(double degrees) => degrees * Math.PI / 180;
    private static double Degrees(double radians) => radians * 180 / Math.PI;
    private static double Mod(double value, double by) => ((value % by) + by) % by;
}
