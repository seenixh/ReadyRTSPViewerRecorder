using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>The date and time's format on the video: what it reads like, for FFmpeg too, and how it's changed.</summary>
public class ClockFormatTests
{
    private static readonly DateTime Evening = new(2026, 12, 20, 20, 5, 5), Morning = new(2026, 1, 5, 0, 7, 9);

    private static string Show(string format, DateTime time) => string.Join("\n", ClockFormat.Lines(format, time));

    private static string Ffmpeg(string format) => string.Join("\n", ClockFormat.FfmpegLines(format, Evening));

    [Fact]
    public void Ready_made_formats()
    {
        Assert.Equal("Sun 12/20/26 8:05:05 PM", Show(ClockFormat.MonthFirst, Evening));
        Assert.Equal("Sun 20/12/26 20:05", Show(ClockFormat.DayFirst, Evening));
        Assert.Equal("Mon 1/5/26 12:07:09 AM", Show(ClockFormat.MonthFirst, Morning));
        Assert.Equal("Mon 05/01/26 00:07", Show(ClockFormat.DayFirst, Morning));
        Assert.Equal(@"%{localtime:%a %#m/%#d/%y %#I\:%M\:%S %p}", Ffmpeg(ClockFormat.MonthFirst));
        Assert.Equal(@"%{localtime:%a %d/%m/%y %H\:%M}", Ffmpeg(ClockFormat.DayFirst));
    }

    [Theory]
    [InlineData("h mm ss M d yyyy tt", "8:05:05 12/20/2026 PM")] // hours minutes seconds month day year AM/PM
    [InlineData("tt h mm", "PM 8:05")]
    [InlineData("HH", "20")]
    [InlineData("yy ddd H mm", "26 Sun 20:05")]
    [InlineData("dddd d MMMM yyyy", "Sunday, 20 December 2026")]
    [InlineData("ddd MMMM d yyyy h mm ss tt", "Sun, December 20, 2026 8:05:05 PM")] // (as in the report about it)
    [InlineData("MMM d yy", "Dec 20, 26")]
    [InlineData("MMMM yyyy d", "December 2026 20")]
    [InlineData("yyyy MMM d", "2026 Dec 20")]
    [InlineData("h mm am", "8:05 pm")]
    [InlineData("d ddd MM", "20 Sun 12")] // (nothing between day and month but the weekday)
    public void Any_order(string format, string expected) => Assert.Equal(expected, Show(format, Evening));

    [Fact]
    public void New_lines_are_lines_and_empty_ones_are_left_out()
    {
        Assert.Equal("12/20\n8:05", Show("M d | h mm", Evening));
        Assert.Equal("8:05", Show("| h mm |", Evening));
        Assert.Equal("%{localtime:%#m/%#d}\n%{localtime:%#I\\:%M}", Ffmpeg("M d | h mm"));
        Assert.Empty(ClockFormat.Lines("", Evening));
        Assert.Empty(ClockFormat.Lines("|", Evening));
    }

    [Fact]
    public void Lowercase_am_pm_is_written_out_for_FFmpeg()
    {
        Assert.Equal(@"%{localtime:%#I\:%M pm}", Ffmpeg("h mm am"));
        Assert.Equal(@"%{localtime:%#I\:%M am}", ClockFormat.FfmpegLines("h mm am", Morning)[0]);
        Assert.True(ClockFormat.ChangesAtNoon("h mm am"));
        Assert.False(ClockFormat.ChangesAtNoon("h mm tt"));
        Assert.Equal("am", Show("am", new DateTime(2026, 1, 1, 11, 59, 59)));
        Assert.Equal("pm", Show("am", new DateTime(2026, 1, 1, 12, 0, 0)));
    }

    [Fact]
    public void Unknown_and_repeated_parts_are_left_out()
    {
        Assert.Equal("d M", ClockFormat.Normalize("d  zz M dd %{x} MMM"));
        Assert.Equal("| |", ClockFormat.Normalize("| | |"));
        Assert.Equal(ClockFormat.Default, ClockFormat.Normalize(null));
        Assert.Equal("", ClockFormat.Normalize(""));
        Assert.Equal("M d", ClockFormat.Normalize("M+%Y d+dot")); // (not a gap; nothing after the last part)
        Assert.Equal("M+dot d", ClockFormat.Normalize("M+dot d"));
        Assert.Equal("M d", ClockFormat.Normalize("M+slash d")); // (the usual one)
    }

    [Fact]
    public void Clicking_parts_puts_them_in_that_order()
    {
        var format = "";
        foreach (var part in new[] { ClockPart.Hours12, ClockPart.Minutes, ClockPart.Seconds, ClockPart.Month, ClockPart.Day, ClockPart.Year, ClockPart.UpperAmPm })
            format = ClockFormat.Add(format, part);
        Assert.Equal("h mm ss M d yy tt", format);
        Assert.Equal(format, ClockFormat.Add(format, ClockPart.Day)); // (it's in already)
        Assert.DoesNotContain(ClockPart.Day, ClockFormat.CanAdd(format));
        Assert.Contains(ClockPart.Weekday, ClockFormat.CanAdd(format));
    }

    [Theory]
    [InlineData("M d h mm tt", ClockPart.Hours24, "M d H mm")]
    [InlineData("M d hh mm am", ClockPart.Hours24, "M d HH mm")]
    [InlineData("HH mm M d", ClockPart.Hours12, "hh mm M d")]
    [InlineData("HH mm", ClockPart.UpperAmPm, "hh mm tt")]
    [InlineData("h mm tt M", ClockPart.LowerAmPm, "h mm am M")]
    [InlineData("M d yy h mm", ClockPart.NewLine, "M d yy | h mm")]
    [InlineData("h mm tt ddd M d", ClockPart.NewLine, "h mm tt | ddd M d")]
    [InlineData("M d yy", ClockPart.NewLine, "M d yy |")]
    public void Added_parts_take_the_right_place(string format, ClockPart part, string expected) =>
        Assert.Equal(expected, ClockFormat.Add(format, part));

    [Fact]
    public void Moving_removing_and_styles()
    {
        Assert.Equal("d M yy", ClockFormat.Move("M d yy", 0, 1));
        Assert.Equal("d yy M", ClockFormat.Move("M d yy", 0, 9));
        Assert.Equal("yy M d", ClockFormat.Move("M d yy", 2, 0));
        Assert.Equal("M d yy", ClockFormat.Move("M d yy", 7, 0));
        Assert.Equal("M yy", ClockFormat.Remove("M d yy", 1));
        Assert.Equal("MMM d yy", ClockFormat.SetStyle("M d yy", 0, "MMM"));
        Assert.Equal("M d yy", ClockFormat.SetStyle("M d yy", 0, "HH")); // (not a way to write a month)
    }

    [Theory]
    [InlineData("space", "Sun December")]
    [InlineData("comma", "Sun, December")]
    [InlineData("slash", "Sun/December")]
    [InlineData("dash", "Sun-December")]
    [InlineData("wide", "Sun - December")]
    [InlineData("dot", "Sun.December")]
    [InlineData("colon", "Sun:December")]
    [InlineData("none", "SunDecember")]
    public void Each_gap_can_be_chosen(string gap, string expected)
    {
        var format = ClockFormat.SetGap("ddd MMMM d", 0, gap);
        Assert.Equal(expected + " 20", Show(format, Evening)); // (the other one stays)
        Assert.Equal(gap, ClockFormat.GapAfter(format, 0)!.Name);
        Assert.Equal(format, ClockFormat.Normalize(format));
    }

    [Fact]
    public void Gaps_that_were_chosen_stay_between_the_same_parts()
    {
        var format = ClockFormat.SetGap("M d yy", 1, "dot"); // 12/20.26
        Assert.Equal("12/20.26", Show(format, Evening));
        Assert.Equal("Sun 12/20.26", Show(ClockFormat.Move(ClockFormat.Add(format, ClockPart.Weekday), 3, 0), Evening));
        Assert.Equal("26/12/20", Show(ClockFormat.Move(format, 2, 0), Evening));
        Assert.Equal("Dec 20.26", Show(ClockFormat.SetStyle(format, 0, "MMM"), Evening));
        Assert.Equal("20-05", Show(ClockFormat.Add("h+dash mm", ClockPart.Hours24), Evening));
        Assert.Equal("8:05pm", Show(ClockFormat.Add("h mm+none tt", ClockPart.LowerAmPm), Evening));
        Assert.Null(ClockFormat.GapAfter("M d | h", 1)); // (at a new line, and after the last)
        Assert.Null(ClockFormat.GapAfter("M d | h", 3));
        Assert.Equal("%{localtime:%B %#d, %Y}", Ffmpeg("MMMM d yyyy"));
    }

    [Theory]
    [InlineData("yyyy MM dd HH", "-", "2026-12-20 20")]
    [InlineData("ddd MMMM d yyyy", "/", "Sun, December 20, 2026")] // (the slash it started with)
    [InlineData("ddd d MMM yyyy", " ", "Sun, 20 Dec 2026")]
    [InlineData("d MMM yyyy", "-", "20-Dec-2026")]
    [InlineData("M d yy", null, "12/20/26")]
    public void One_separator_for_the_date_carries_on(string format, string? separator, string expected) =>
        Assert.Equal(expected, Show(ClockFormat.WithDateSeparator(format, separator), Evening));

    /// <summary>Settings from before: the same date and time as they had.</summary>
    [Theory]
    [InlineData(TimestampFormat.YearMonthDay, false, false, "2026-12-20 20:05:05", @"%{localtime:%Y-%m-%d %H\:%M\:%S}")]
    [InlineData(TimestampFormat.DayMonthYear, false, false, "20/12/2026 20:05:05", @"%{localtime:%d/%m/%Y %H\:%M\:%S}")]
    [InlineData(TimestampFormat.MonthDayYear12h, false, false, "12/20/2026 08:05:05 PM", @"%{localtime:%m/%d/%Y %I\:%M\:%S %p}")]
    [InlineData(TimestampFormat.MonthDayYear12h, true, false, "12/20/2026 8:05:05 PM", @"%{localtime:%m/%d/%Y %#I\:%M\:%S %p}")]
    [InlineData(TimestampFormat.WeekdayDate, false, false, "Sun 20 Dec 2026 20:05:05", @"%{localtime:%a %d %b %Y %H\:%M\:%S}")]
    [InlineData(TimestampFormat.TimeOnly, false, true, "20:05:05", @"%{localtime:%H\:%M\:%S}")]
    [InlineData(TimestampFormat.YearMonthDay, false, true, "2026-12-20\n20:05:05", "%{localtime:%Y-%m-%d}\n%{localtime:%H\\:%M\\:%S}")]
    public void Old_formats_carry_on(TimestampFormat old, bool noZero, bool twoLines, string expected, string ffmpeg)
    {
        var format = ClockFormat.FromOld(old, noZero, twoLines);
        Assert.Equal(expected, Show(format, Evening));
        Assert.Equal(ffmpeg, Ffmpeg(format));
        Assert.Equal(format, ClockFormat.Normalize(format));
    }
}
