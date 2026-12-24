using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>Changing the overlay in a recording that's running: what's sent to FFmpeg, and when it has to start again.</summary>
public class OverlayDrawingTests
{
    private static OverlayBlock Block(string name, bool shown, params (string Name, string Value)[] changed)
    {
        var options = new List<(string Name, string Value)>
        {
            ("fontfile", "C:/Windows/Fonts/segoeui.ttf"), ("textfile", $"C:/x/{name}.txt"), ("fontsize", "20*h/1080"),
            ("fontcolor", "0xFFFFFF"), ("borderw", "2"), ("bordercolor", "0x000000"), ("text_align", "L"),
            ("x", "max(2,min(w-tw-2,0*w))"), ("y", "max(2,min(h-th-2,0*h))"), ("box", "0"), ("reload", "50"),
        };
        foreach (var change in changed)
        {
            options.RemoveAll(o => o.Name == change.Name);
            options.Add(change);
        }
        return new(name, shown, options);
    }

    private static OverlayDrawing Drawing(params (string Name, string Value)[] clock) => new([Block("clock", true, clock), Block("text", false)]);

    private static string[] Lines(OverlayDrawing wanted, OverlayDrawing running) =>
        wanted.ChangesFrom(running.Start())!.Select(c => c.Line).ToArray();

    [Fact]
    public void MovingItIsSentToTheRunningFfmpeg()
    {
        // From the top left to the bottom left: the recording that kept the old place for two days
        var wanted = Drawing(("y", "max(2,min(h-th-2,0.98*h-0*h/1080-th))"));
        Assert.Equal(["cdrawtext@clock -1 y max(2,min(h-th-2,0.98*h-0*h/1080-th))\n"], Lines(wanted, Drawing()));
    }

    [Fact]
    public void NothingChangedSendsNothing() => Assert.Empty(Lines(Drawing(), Drawing()));

    [Fact]
    public void OnceChangedItIsntSentAgain()
    {
        var running = Drawing().Start();
        var wanted = Drawing(("fontsize", "40*h/1080"), ("fontcolor", "0xFF0000"));
        foreach (var change in wanted.ChangesFrom(running)!) running[OverlayDrawing.Key(change.Block, change.Option)] = change.Value;
        Assert.Empty(wanted.ChangesFrom(running)!);
    }

    [Fact]
    public void ANewFontNeedsFfmpegStartedAgain() =>
        Assert.Null(Drawing(("fontfile", "C:/Windows/Fonts/arial.ttf"), ("y", "5")).ChangesFrom(Drawing().Start()));

    [Fact]
    public void AFontOfABlockThatIsntShownDoesnt()
    {
        var wanted = new OverlayDrawing([Block("clock", true), Block("text", false, ("fontfile", "C:/Windows/Fonts/arial.ttf"), ("x", "9"))]);
        Assert.Empty(Lines(wanted, Drawing()));
    }

    [Fact]
    public void ARecordingWithoutItNeedsFfmpegStartedAgainOnlyWhenThereIsSomethingToShow()
    {
        Assert.Null(Drawing().ChangesFrom(null));
        Assert.Empty(new OverlayDrawing([Block("clock", false), Block("text", false)]).ChangesFrom(null)!);
    }

    [Fact]
    public void ABackgroundIsTurnedOnOnceItHasItsLookAndOffFirst()
    {
        (string, string)[] on = [("box", "1"), ("boxcolor", "0x102030@0.5"), ("boxborderw", "4|8"), ("y", "5")];
        Assert.Equal(["y", "boxborderw", "boxcolor", "box"], Drawing(on).ChangesFrom(Drawing().Start())!.Select(c => c.Option));
        // Off: only the switch is sent, not the look nobody sees.
        Assert.Equal(["box", "y"], Drawing(("y", "7")).ChangesFrom(Drawing(on).Start())!.Select(c => c.Option));
    }

    [Fact]
    public void TheOutlinesColorIsntSentWhileItsOff() =>
        Assert.Equal(["borderw"], Drawing(("borderw", "0"), ("bordercolor", "0x123456")).ChangesFrom(Drawing().Start())!.Select(c => c.Option));

    [Fact]
    public void ABlockTurnedOffLosesItsBackground()
    {
        var running = Drawing(("box", "1"), ("boxcolor", "0x000000@1"), ("boxborderw", "4|8"));
        var wanted = new OverlayDrawing([Block("clock", false, ("y", "77")), Block("text", false)]);
        Assert.Equal(["cdrawtext@clock -1 box 0\n"], Lines(wanted, running));
        Assert.False(wanted.ShowsAnything);
    }

    [Fact]
    public void AValueFfmpegWouldCutOffStartsItAgain() =>
        Assert.Null(Drawing(("x", new string('1', 256))).ChangesFrom(Drawing().Start()));

    [Fact]
    public void TheFilterNamesEachBlockAndEscapesValues()
    {
        var filter = new OverlayDrawing([Block("clock", true, ("textfile", "C:/it's/a.txt")), Block("text", false)]).Filter;
        Assert.StartsWith("drawtext@clock=fontfile='C\\:/Windows/Fonts/segoeui.ttf':", filter);
        Assert.Contains(",drawtext@text=", filter);
        Assert.Contains("textfile='C\\:/it\\'\\''s/a.txt'", filter);
        Assert.Contains(":fontcolor=0xFFFFFF:borderw=2:", filter);
    }

    [Fact]
    public void SameGoesByWhatsShownToo()
    {
        Assert.True(Drawing().Same(Drawing()));
        Assert.False(Drawing().Same(Drawing(("y", "5"))));
        Assert.False(Drawing().Same(new OverlayDrawing([Block("clock", true), Block("text", true)])));
        Assert.False(Drawing().Same(null));
    }
}
