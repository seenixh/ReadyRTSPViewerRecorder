using System.Text;
using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>The logs Setup writes while it updates the app: masked, moved to the logs folder, and deleted once old.</summary>
public sealed class UpdateLogsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rrvr-update-logs-" + Guid.NewGuid().ToString("N"));
    private string From => Path.Combine(_root, "from");
    private string Logs => Path.Combine(_root, "logs");

    // As Setup writes it (another account's folder, so it doesn't matter who runs the tests)
    private static readonly string SetupLog =
        "2026-12-20 07:14:25.152   Log opened. (Time zone: UTC-05:00)\r\n" +
        "2026-12-20 07:14:25.160   Setup command line: /LOG=\"C:\\Users\\someone\\AppData\\Roaming\\RtspRecorder\\logs\\update-1.15.0.txt\"\r\n" +
        "2026-12-20 07:14:33.700   Dest filename: C:\\Users\\someone\\AppData\\Local\\Programs\\RTSP Recorder\\RtspRecorder.dll\r\n" +
        "2026-12-20 07:14:43.332   Log closed.\r\n";

    public UpdateLogsTests()
    {
        Directory.CreateDirectory(From);
        Directory.CreateDirectory(Logs);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Put(string folder, string name, string text, DateTime? written = null)
    {
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, text, new UTF8Encoding(true));
        if (written is { } t) File.SetLastWriteTimeUtc(file, t);
        return file;
    }

    [Fact]
    public void MovesItMasked()
    {
        var written = DateTime.UtcNow.AddHours(-5);
        var file = Put(From, UpdateLogs.NameFor("1.15.0"), SetupLog, written);

        Assert.True(UpdateLogs.TidyUp(From, Logs));

        Assert.False(File.Exists(file));
        var target = Path.Combine(Logs, "update-1.15.0.txt");
        var lines = File.ReadAllLines(target);
        Assert.Equal(UpdateLogs.MaskedLine, lines[0]);
        Assert.Equal(5, lines.Length); // nothing lost
        Assert.DoesNotContain("someone", string.Join("\n", lines));
        Assert.Contains(@"C:\Users\<user>\AppData\Local\Programs\RTSP Recorder\RtspRecorder.dll", lines[3]);
        Assert.Equal(written, File.GetLastWriteTimeUtc(target), TimeSpan.FromSeconds(1));
        Assert.Single(Directory.GetFiles(Logs));
    }

    [Fact]
    public void MasksOnesAlreadyInTheLogsFolderOnce()
    {
        var file = Put(Logs, "update-1.14.0.txt", SetupLog);
        Assert.True(UpdateLogs.TidyUp(From, Logs));
        var masked = File.ReadAllText(file);
        Assert.DoesNotContain("someone", masked);

        Assert.True(UpdateLogs.TidyUp(From, Logs));
        Assert.Equal(masked, File.ReadAllText(file));
    }

    [Fact]
    public void WaitsForSetupToFinishWriting()
    {
        var file = Put(From, "update-1.15.0.txt", SetupLog);
        using (new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.Read)) // as Setup holds it
        {
            Assert.False(UpdateLogs.TidyUp(From, Logs));
            Assert.True(File.Exists(file));
            Assert.Empty(Directory.GetFiles(Logs));
        }
        Assert.True(UpdateLogs.TidyUp(From, Logs));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void LeavesOtherFilesAlone()
    {
        var installer = Put(From, "ReadyRTSPViewerRecorder-1.16.0-Setup.exe", "x");
        var daily = Put(Logs, "RtspRecorder_2026-12-20.log", SetupLog);
        Assert.True(UpdateLogs.TidyUp(From, Logs));
        Assert.True(File.Exists(installer));
        Assert.Equal(SetupLog, File.ReadAllText(daily));
    }

    [Fact]
    public void FoldersThatArentThereAreNoProblem() =>
        Assert.True(UpdateLogs.TidyUp(Path.Combine(_root, "none"), Path.Combine(_root, "none either")));

    [Fact]
    public void DeletesOnlyOldOnes()
    {
        var old = Put(Logs, "update-1.9.0.txt", SetupLog, DateTime.UtcNow.AddDays(-31));
        var recent = Put(Logs, "update-1.15.0.txt", SetupLog, DateTime.UtcNow.AddDays(-29));
        var other = Put(Logs, "notes.txt", "mine", DateTime.UtcNow.AddDays(-400));
        UpdateLogs.DeleteOld(Logs, UpdateLogs.Pattern, TimeSpan.FromDays(30));
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent));
        Assert.True(File.Exists(other));
    }

    [Theory]
    [InlineData("update-1.16.0.txt", true)]
    [InlineData("ReadyRTSPViewerRecorder-1.16.0-Setup.exe", false)]
    [InlineData("update-1.16.0.exe", false)]
    public void KnowsItsOwn(string name, bool one) => Assert.Equal(one, UpdateLogs.IsOne(name));
}
