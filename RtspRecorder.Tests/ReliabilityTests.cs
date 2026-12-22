using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>The hour the clock goes through twice, when the clocks go back.</summary>
public class ClockChangeTests
{
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly TimeZoneInfo LordHowe = TimeZoneInfo.FindSystemTimeZoneById("Australia/Lord_Howe");

    private static DateTime Utc(string time) => DateTime.SpecifyKind(DateTime.Parse(time), DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-11-01T05:59:59", false)] // 1:59:59, the first time
    [InlineData("2026-11-01T06:00:00", true)]  // 1:00:00 again
    [InlineData("2026-11-01T06:59:59", true)]  // 1:59:59 again
    [InlineData("2026-11-01T07:00:00", false)] // 2:00:00, which happens once
    [InlineData("2026-11-01T09:00:00", false)]
    [InlineData("2026-03-08T07:30:00", false)] // the clocks go forward: no time happens twice
    [InlineData("2026-07-01T12:00:00", false)]
    public void NewYorkRepeatsOneHour(string utc, bool repeat) =>
        Assert.Equal(repeat, ClockChange.RepeatAt(Utc(utc), NewYork) != null);

    [Fact]
    public void SaysWhenItStartsAndEnds()
    {
        Assert.Equal((Utc("2026-10-25T01:00:00"), Utc("2026-10-25T02:00:00")), ClockChange.RepeatAt(Utc("2026-10-25T01:20:00"), Berlin));
        // Half an hour there
        Assert.Equal((Utc("2026-04-04T15:00:00"), Utc("2026-04-04T15:30:00")), ClockChange.RepeatAt(Utc("2026-04-04T15:10:00"), LordHowe));
    }

    [Fact]
    public void NeverInAZoneWithoutClockChanges()
    {
        for (var t = Utc("2026-01-01T00:00:00"); t.Year == 2026; t = t.AddHours(1)) Assert.Null(ClockChange.RepeatAt(t, TimeZoneInfo.Utc));
    }

    [Fact]
    public void NoTwoRecordingsInAYearGetTheSameName()
    {
        // Every quarter of an hour, on the clock: the names that would be used, with the suffix in the repeated hour.
        var plain = new HashSet<string>();
        var names = new HashSet<string>();
        int same = 0;
        for (var t = Utc("2026-01-01T05:00:00"); t < Utc("2027-01-01T05:00:00"); t = t.AddMinutes(15))
        {
            var clock = TimeZoneInfo.ConvertTimeFromUtc(t, NewYork).ToString("yyyy-MM-dd_HH-mm-ss");
            if (!plain.Add(clock)) same++;
            Assert.True(names.Add((ClockChange.RepeatAt(t, NewYork) != null ? "camera_repeat_" : "camera_") + clock), clock);
        }
        Assert.Equal(4, same); // (without it, four recordings would have been overwritten)
    }
}

/// <summary>Noticing that nothing is being recorded.</summary>
public class RecordingWatchTests
{
    private static readonly DateTime Clock = new(2026, 12, 21, 14, 0, 0);
    private readonly RecordingWatch _watch = new();
    private long _now = 5_000_000;
    private long _size;

    public RecordingWatchTests() => _watch.Start(_now, Clock);

    private DateTime Time => Clock.AddMilliseconds(_now - 5_000_000);

    /// <summary>Seconds go by, one check each; what the checks said other than nothing.</summary>
    private List<RecordingWatch.Change> Run(int seconds, string? file, int bytesPerSecond)
    {
        var changes = new List<RecordingWatch.Change>();
        for (int i = 0; i < seconds; i++)
        {
            _now += 1000;
            _size += bytesPerSecond;
            var change = _watch.Check(_now, Time, file, file == null ? 0 : _size);
            if (change != RecordingWatch.Change.None) changes.Add(change);
        }
        return changes;
    }

    [Fact]
    public void QuietWhileRecording()
    {
        Assert.Empty(Run(600, "a.mp4", 100_000));
        _size = 0;
        Assert.Empty(Run(600, "b.mp4", 100_000)); // the next file, smaller than the last
        Assert.False(_watch.Down);
    }

    [Fact]
    public void ShortGapsDontCount()
    {
        Run(10, "a.mp4", 100_000);
        Assert.Empty(Run(59, null, 0));
        Assert.Empty(Run(10, "a.mp4", 100_000));
        // A file that only grows every 30 seconds (a camera with few keyframes)
        for (int i = 0; i < 10; i++)
        {
            Assert.Empty(Run(29, "a.mp4", 0));
            Assert.Empty(Run(1, "a.mp4", 100_000));
        }
    }

    [Fact]
    public void ToldOnceAfterAMinuteAndOnceWhenItsBack()
    {
        Run(10, "a.mp4", 100_000);
        var last = Time;
        Assert.Equal([RecordingWatch.Change.Stopped], Run(3600, null, 0));
        Assert.True(_watch.Down);
        Assert.Equal(last, _watch.Since);
        Assert.Equal([RecordingWatch.Change.Back], Run(60, "b.mp4", 100_000));
        Assert.False(_watch.Down);
    }

    [Fact]
    public void ACameraThatNeverAnswersIsToldAboutToo()
    {
        Assert.Empty(Run(59, null, 0));
        Assert.Equal([RecordingWatch.Change.Stopped], Run(1, null, 0));
        Assert.Equal(Clock, _watch.Since);
    }

    [Fact]
    public void AFrozenFileCounts()
    {
        Run(10, "a.mp4", 100_000);
        Assert.Equal([RecordingWatch.Change.Stopped], Run(120, "a.mp4", 0));
    }

    [Fact]
    public void FilesWithOnlyAHeaderDontCountAsRecording()
    {
        // Each try leaves a new file of about a kilobyte (a full drive, or a camera that hangs up)
        var changes = new List<RecordingWatch.Change>();
        for (int i = 0; i < 20; i++)
        {
            _size = 0;
            changes.AddRange(Run(2, $"{i}.mp4", 700));
            changes.AddRange(Run(4, null, 0));
        }
        Assert.Equal([RecordingWatch.Change.Stopped], changes);
    }

    [Fact]
    public void AfterSleepTheCameraGetsItsMinute()
    {
        Run(10, "a.mp4", 100_000);
        _now += 8 * 3600_000L; // asleep
        Assert.Empty(Run(1, "a.mp4", 0));
        Assert.Equal(8, _watch.Paused!.Value.TotalHours, 2);
        Assert.Empty(Run(50, null, 0));
        Assert.Null(_watch.Paused);
        Assert.Empty(Run(30, "b.mp4", 100_000));
    }
}

/// <summary>The settings file and the copy kept beside it.</summary>
public sealed class SafeFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("safefile-").FullName;
    private string Main => Path.Combine(_folder, "settings.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string? Parse(string text) => text.StartsWith("ok") ? text : throw new FormatException("not ok");

    [Fact]
    public void WritesTheFileAndACopy()
    {
        SafeFile.Write(Main, "ok 1");
        SafeFile.Write(Main, "ok 2 é");
        Assert.Equal(("ok 2 é", null), SafeFile.Read(Main, Parse));
        Assert.Equal("ok 2 é", File.ReadAllText(Path.Combine(_folder, "settings.backup.json")));
        Assert.Equal(2, Directory.GetFiles(_folder).Length); // no leftovers
    }

    [Theory]
    [InlineData("")]              // emptied
    [InlineData("\0\0\0\0\0\0")]  // what a power cut can leave: the right length, but nothing in it
    [InlineData("{ \"half")]
    public void ADamagedFileComesBackFromTheCopy(string damaged)
    {
        SafeFile.Write(Main, "ok 1");
        File.WriteAllText(Main, damaged);
        var (value, problem) = SafeFile.Read(Main, Parse);
        Assert.Equal("ok 1", value);
        Assert.NotNull(problem);
        Assert.Equal(("ok 1", null), SafeFile.Read(Main, Parse)); // put right
    }

    [Fact]
    public void WithBothDamagedTheFileIsKeptAside()
    {
        File.WriteAllText(Main, "broken");
        File.WriteAllText(SafeFile.BackupOf(Main), "broken too");
        var (value, problem) = SafeFile.Read(Main, Parse);
        Assert.Null(value);
        Assert.NotNull(problem);
        Assert.Equal("broken", File.ReadAllText(SafeFile.DamagedOf(Main)));
    }

    [Fact]
    public void DeletingTheFileStartsAfresh()
    {
        SafeFile.Write(Main, "ok 1");
        File.Delete(Main);
        Assert.Equal((null, null), SafeFile.Read(Main, Parse));
    }

    [Fact]
    public void AFileFromBeforeGetsItsCopyWhenRead()
    {
        File.WriteAllText(Main, "ok old");
        SafeFile.Read(Main, Parse);
        Assert.Equal("ok old", File.ReadAllText(SafeFile.BackupOf(Main)));
    }
}
