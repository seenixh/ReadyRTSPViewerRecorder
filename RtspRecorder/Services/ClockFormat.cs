using System.Globalization;

namespace RtspRecorder.Services;

/// <summary>The formats that could be picked up to 1.15.0; only read, to carry on with the one that was chosen.</summary>
public enum TimestampFormat
{
    YearMonthDay,     // 2026-11-28 14:05:09
    DayMonthYear,     // 28/11/2026 14:05:09
    MonthDayYear12h,  // 11/28/2026 02:05:09 PM (or 2:05:09 PM)
    WeekdayDate,      // Sat 28 Nov 2026 14:05:09
    TimeOnly,         // 14:05:09
}

/// <summary>What the date and time on the video can be made of.</summary>
public enum ClockPart
{
    Weekday,
    Month,
    Day,
    Year,
    Hours12,
    Hours24,
    Minutes,
    Seconds,
    UpperAmPm,
    LowerAmPm,
    NewLine,
}

/// <summary>
/// The date and time's format: its parts in the order they appear, written with a space between them ("ddd M d yy h mm
/// ss tt"). What goes between two parts follows from what they are (see <see cref="Usual"/>), so the parts can go in any
/// order: 12/21/26, but December 21, 2026. Where something else was chosen, it's written after the part before it, by
/// name: "yyyy+dash MM+dash dd".
/// Each part is written for .NET (the preview and the live picture) and for FFmpeg's strftime (recordings), both in
/// English.
/// </summary>
public static class ClockFormat
{
    /// <summary>The two ready-made formats: Sun 12/21/26 8:05:05 PM and Sun 21/12/26 14:55.</summary>
    public const string MonthFirst = "ddd M d yy h mm ss tt", DayFirst = "ddd dd MM yy HH mm";

    /// <summary>What new settings start with: 2026-11-28 14:05:09.</summary>
    public const string Default = "yyyy+dash MM+dash dd HH mm ss";

    /// <summary>What can go between two parts.</summary>
    public sealed record Gap(string Name, string Text, string Label);

    public static readonly IReadOnlyList<Gap> Gaps =
    [
        new("space", " ", "Space"),
        new("comma", ", ", "Comma and space"),
        new("slash", "/", "Slash"),
        new("dash", "-", "Dash"),
        new("wide", " - ", "Dash with spaces"),
        new("dot", ".", "Dot"),
        new("colon", ":", "Colon"),
        new("none", "", "Nothing"),
    ];

    private static readonly Gap Space = Gaps[0], Comma = Gaps[1], Slash = Gaps[2], Colon = Gaps[6];

    private const int MostNewLines = 2;

    /// <summary>One way to write a part. (%#d is a number without its leading zero in Windows' strftime, which FFmpeg's
    /// drawtext uses.)</summary>
    public sealed record Style(string Token, ClockPart Part, string Net, string Strftime);

    /// <summary>A part in a format, and what was chosen to go after it (null = the usual, see <see cref="Usual"/>).</summary>
    public sealed record Piece(Style Style, Gap? After = null)
    {
        public ClockPart Part => Style.Part;
        public string Token => Style.Token;
    }

    private static readonly Style[] Styles =
    [
        new("ddd", ClockPart.Weekday, "ddd", "%a"),
        new("dddd", ClockPart.Weekday, "dddd", "%A"),
        new("M", ClockPart.Month, "%M", "%#m"),
        new("MM", ClockPart.Month, "MM", "%m"),
        new("MMM", ClockPart.Month, "MMM", "%b"),
        new("MMMM", ClockPart.Month, "MMMM", "%B"),
        new("d", ClockPart.Day, "%d", "%#d"),
        new("dd", ClockPart.Day, "dd", "%d"),
        new("yy", ClockPart.Year, "yy", "%y"),
        new("yyyy", ClockPart.Year, "yyyy", "%Y"),
        new("h", ClockPart.Hours12, "%h", "%#I"),
        new("hh", ClockPart.Hours12, "hh", "%I"),
        new("H", ClockPart.Hours24, "%H", "%#H"),
        new("HH", ClockPart.Hours24, "HH", "%H"),
        new("mm", ClockPart.Minutes, "mm", "%M"),
        new("ss", ClockPart.Seconds, "ss", "%S"),
        new("tt", ClockPart.UpperAmPm, "tt", "%p"),
        new("am", ClockPart.LowerAmPm, "", ""), // (strftime can't: see FfmpegLines)
        new("|", ClockPart.NewLine, "", ""),
    ];

    private static readonly Dictionary<string, Style> ByToken = Styles.ToDictionary(s => s.Token, StringComparer.Ordinal);

    /// <summary>The ways to write a part, the usual one first.</summary>
    public static IReadOnlyList<Style> StylesOf(ClockPart part) => Styles.Where(s => s.Part == part).ToList();

    /// <summary>The format's parts, in order: each once (new lines twice at most), leaving out what isn't known.</summary>
    public static IReadOnlyList<Piece> Parse(string? format)
    {
        var parts = new List<Piece>();
        foreach (var word in (format ?? Default).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var (token, after) = word.IndexOf('+') is var plus and > 0 ? (word[..plus], word[(plus + 1)..]) : (word, null);
            if (ByToken.TryGetValue(token, out var style) && parts.Count(p => p.Part == style.Part) < Most(style.Part))
                parts.Add(new Piece(style, Gaps.FirstOrDefault(g => g.Name == after)));
        }
        return parts;
    }

    private static int Most(ClockPart part) => part == ClockPart.NewLine ? MostNewLines : 1;

    /// <summary>The format in writing. A gap that's the usual one anyway, or has nothing after it, isn't written.</summary>
    private static string Join(IReadOnlyList<Piece> parts) => string.Join(' ', parts.Select((p, i) =>
        p.After != null && HasGap(parts, i) && p.After != Usual(parts, i) ? $"{p.Token}+{p.After.Name}" : p.Token));

    public static string Normalize(string? format) => Join(Parse(format));

    // ------------------------------------------------------------------ between the parts

    /// <summary>Something goes between this part and the next: there is one, on the same line.</summary>
    private static bool HasGap(IReadOnlyList<Piece> parts, int index) =>
        index >= 0 && index < parts.Count - 1 && parts[index].Part != ClockPart.NewLine && parts[index + 1].Part != ClockPart.NewLine;

    /// <summary>
    /// What usually goes after a part: a colon between hours, minutes and seconds; in the date, slashes between numbers
    /// (Mon 12/21/26), but with the month's name Mon, December 21, 2026 or Mon, 21 December 2026; and otherwise a space.
    /// </summary>
    private static Gap Usual(IReadOnlyList<Piece> parts, int index)
    {
        ClockPart left = parts[index].Part, right = parts[index + 1].Part;
        if (IsTime(left) && IsTime(right)) return Colon;
        bool named = parts.Any(p => p.Token is "MMM" or "MMMM");
        if (left == ClockPart.Weekday && IsDate(right)) return named ? Comma : Space;
        if (!IsDate(left) || !IsDate(right)) return Space;
        if (!named) return Slash;
        bool afterMonth = index > 0 && parts[index - 1].Part == ClockPart.Month;
        return left == ClockPart.Day && right == ClockPart.Year && afterMonth ? Comma : Space;
    }

    private static Gap After(IReadOnlyList<Piece> parts, int index) => parts[index].After ?? Usual(parts, index);

    /// <summary>What goes between a part and the next one; null after the last part and at a new line.</summary>
    public static Gap? GapAfter(string? format, int index) => Parse(format) is var parts && HasGap(parts, index) ? After(parts, index) : null;

    public static string SetGap(string? format, int index, string name)
    {
        var parts = Parse(format).ToList();
        if (HasGap(parts, index) && Gaps.FirstOrDefault(g => g.Name == name) is { } gap) parts[index] = parts[index] with { After = gap };
        return Join(parts);
    }

    /// <summary>After a change: a gap that was chosen stays only between the same two parts.</summary>
    private static string Settle(IReadOnlyList<Piece> before, List<Piece> parts)
    {
        for (int i = 0; i < parts.Count; i++)
        {
            if (parts[i].After == null) continue;
            int was = before.ToList().FindIndex(p => Kind(p.Part) == Kind(parts[i].Part));
            bool same = was >= 0 && was < before.Count - 1 && i < parts.Count - 1 && Kind(before[was + 1].Part) == Kind(parts[i + 1].Part);
            if (!same) parts[i] = parts[i] with { After = null };
        }
        return Join(parts);

        static ClockPart Kind(ClockPart part) => part switch
        {
            ClockPart.Hours24 => ClockPart.Hours12,
            ClockPart.LowerAmPm => ClockPart.UpperAmPm,
            _ => part,
        };
    }

    // ------------------------------------------------------------------ writing the time

    /// <summary>One part of a moment, say "PM" or "Mon".</summary>
    public static string Text(Style part, DateTime time) => part.Part switch
    {
        ClockPart.NewLine => "",
        ClockPart.LowerAmPm => time.Hour < 12 ? "am" : "pm",
        _ => time.ToString(part.Net, CultureInfo.InvariantCulture),
    };

    /// <summary>A moment in this format, a line at a time (none if the format has no parts).</summary>
    public static IReadOnlyList<string> Lines(string? format, DateTime time) => Lines(format, part => Text(part, time));

    /// <summary>
    /// The same for FFmpeg's drawtext, which fills in the time itself for every frame. Its strftime has no lowercase
    /// am/pm, so that's written out for <paramref name="now"/>: a recording's file has to be written again when it
    /// changes (see <see cref="ChangesAtNoon"/>).
    /// </summary>
    public static IReadOnlyList<string> FfmpegLines(string? format, DateTime now) =>
        Lines(format, part => part.Part == ClockPart.LowerAmPm ? Text(part, now) : part.Strftime)
            // Inside %{...} a colon separates arguments, so the ones in the format are escaped.
            .Select(line => "%{localtime:" + line.Replace(":", "\\:") + "}").ToList();

    private static List<string> Lines(string? format, Func<Style, string> write)
    {
        var lines = new List<string>();
        var line = "";
        var parts = Parse(format);
        for (int i = 0; i < parts.Count; i++)
        {
            line += write(parts[i].Style);
            if (HasGap(parts, i)) line += After(parts, i).Text;
            if (parts[i].Part != ClockPart.NewLine && i < parts.Count - 1) continue;
            if (line.Length > 0) lines.Add(line);
            line = "";
        }
        return lines;
    }

    private static bool IsDate(ClockPart part) => part is ClockPart.Day or ClockPart.Month or ClockPart.Year;

    private static bool IsTime(ClockPart part) => part is ClockPart.Hours12 or ClockPart.Hours24 or ClockPart.Minutes or ClockPart.Seconds;

    private static bool IsAmPm(ClockPart part) => part is ClockPart.UpperAmPm or ClockPart.LowerAmPm;

    public static bool Has(string? format, ClockPart part) => Parse(format).Any(p => p.Part == part);

    /// <summary>A 12-hour clock (the weather's sunrise and sunset are written the same way).</summary>
    public static bool IsTwelveHour(string? format) => Has(format, ClockPart.Hours12);

    /// <summary>The text for FFmpeg is another one after noon and after midnight (a lowercase am/pm).</summary>
    public static bool ChangesAtNoon(string? format) => Has(format, ClockPart.LowerAmPm);

    // ------------------------------------------------------------------ changing the format

    /// <summary>The parts that can still be added.</summary>
    public static IReadOnlyList<ClockPart> CanAdd(string? format)
    {
        var parts = Parse(format);
        return Enum.GetValues<ClockPart>().Where(part => parts.Count(p => p.Part == part) < Most(part)).ToList();
    }

    /// <summary>
    /// Adds a part at the end, so clicking them one after another puts them in that order. Some take another's place:
    /// AM/PM and am/pm each other's, and the 24-hour hours the 12-hour ones' (AM/PM goes, too) and the other way round;
    /// AM/PM makes the hours 12-hour. The first new line goes between the date and the time when they're next to each
    /// other.
    /// </summary>
    public static string Add(string? format, ClockPart part)
    {
        var before = Parse(format);
        var parts = before.ToList();
        if (parts.Count(p => p.Part == part) >= Most(part)) return Join(parts);
        var added = new Piece(StylesOf(part)[0]);

        switch (part)
        {
            case ClockPart.Hours24:
                parts.RemoveAll(p => IsAmPm(p.Part));
                if (Swap(ClockPart.Hours12, "hh", "HH", "H")) return Settle(before, parts);
                added = new Piece(ByToken["HH"]);
                break;
            case ClockPart.Hours12:
                if (Swap(ClockPart.Hours24, "HH", "hh", "h")) return Settle(before, parts);
                break;
            case ClockPart.UpperAmPm or ClockPart.LowerAmPm:
                Swap(ClockPart.Hours24, "HH", "hh", "h");
                int other = parts.FindIndex(p => IsAmPm(p.Part));
                if (other < 0) break;
                parts[other] = added with { After = parts[other].After };
                return Settle(before, parts);
            case ClockPart.NewLine:
                for (int i = 1; i < parts.Count; i++)
                {
                    bool dateThenTime = (IsDate(parts[i - 1].Part) || parts[i - 1].Part == ClockPart.Weekday) && IsTime(parts[i].Part);
                    bool timeThenDate = (IsTime(parts[i - 1].Part) || IsAmPm(parts[i - 1].Part))
                                        && (IsDate(parts[i].Part) || parts[i].Part == ClockPart.Weekday);
                    if (!dateThenTime && !timeThenDate) continue;
                    parts.Insert(i, added);
                    return Settle(before, parts);
                }
                break;
        }
        parts.Add(added);
        return Settle(before, parts);

        // The hours' other kind, in the same place, with a leading zero if they had one
        bool Swap(ClockPart from, string withZero, string newWithZero, string newWithout)
        {
            int at = parts.FindIndex(p => p.Part == from);
            if (at < 0) return false;
            parts[at] = parts[at] with { Style = ByToken[parts[at].Token == withZero ? newWithZero : newWithout] };
            return true;
        }
    }

    public static string Remove(string? format, int index)
    {
        var before = Parse(format);
        var parts = before.ToList();
        if (index >= 0 && index < parts.Count) parts.RemoveAt(index);
        return Settle(before, parts);
    }

    /// <summary>Moves the part at <paramref name="from"/> to be the one at <paramref name="to"/>.</summary>
    public static string Move(string? format, int from, int to)
    {
        var before = Parse(format);
        var parts = before.ToList();
        if (from < 0 || from >= parts.Count) return Join(parts);
        var part = parts[from];
        parts.RemoveAt(from);
        parts.Insert(Math.Clamp(to, 0, parts.Count), part);
        return Settle(before, parts);
    }

    /// <summary>Writes the part at <paramref name="index"/> another way (Dec instead of 12).</summary>
    public static string SetStyle(string? format, int index, string token)
    {
        var parts = Parse(format).ToList();
        if (index >= 0 && index < parts.Count && ByToken.TryGetValue(token, out var style) && style.Part == parts[index].Part)
            parts[index] = parts[index] with { Style = style };
        return Join(parts);
    }

    // ------------------------------------------------------------------ settings from before 1.16

    public static string FromOld(TimestampFormat old, bool hourWithoutZero, bool twoLines)
    {
        var (date, time) = old switch
        {
            TimestampFormat.DayMonthYear => ("dd MM yyyy", "HH mm ss"),
            TimestampFormat.MonthDayYear12h => ("MM dd yyyy", hourWithoutZero ? "h mm ss tt" : "hh mm ss tt"),
            TimestampFormat.WeekdayDate => ("ddd+space dd MMM yyyy", "HH mm ss"),
            TimestampFormat.TimeOnly => ("", "HH mm ss"),
            _ => ("yyyy+dash MM+dash dd", "HH mm ss"),
        };
        return Normalize(date.Length == 0 ? time : date + (twoLines ? " | " : " ") + time);
    }

    /// <summary>One separator for the whole date (test versions of 1.16 had that): now between each two parts of it. A
    /// slash next to a month's name was only the one it started with, so that gets the usual gaps.</summary>
    public static string WithDateSeparator(string? format, string? separator)
    {
        var parts = Parse(format).ToList();
        var gap = Gaps.FirstOrDefault(g => g.Text == separator);
        for (int i = 0; gap != null && gap != Slash && i < parts.Count - 1; i++)
        {
            if (parts[i].After == null && IsDate(parts[i].Part) && IsDate(parts[i + 1].Part)) parts[i] = parts[i] with { After = gap };
        }
        return Join(parts);
    }
}
