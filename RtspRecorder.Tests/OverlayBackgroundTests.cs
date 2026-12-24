using System.Text.Json;
using System.Text.Json.Serialization;
using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>The outline and background of the date, time, weather and text: their settings, and what FFmpeg is told.</summary>
public class OverlayBackgroundTests
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    [Fact]
    public void ThereIsNoneUntilItsTurnedOn()
    {
        foreach (OverlayItem item in new OverlayItem[] { new TimestampOverlay(), new TextOverlay() })
        {
            Assert.False(item.HasBackground);
            Assert.Empty(item.FfmpegBackground(1080));
            Assert.Equal((item.OutlineWidth, item.OutlineWidth), item.MarginPixels(1080));
            Assert.Equal(0, item.BackgroundReach);
        }
    }

    [Fact]
    public void SettingsFromBeforeHaveNone()
    {
        var old = JsonSerializer.Deserialize<OverlaySettings>("""{"Timestamp":{"Enabled":true,"Size":40},"Text":{"Enabled":true}}""", Json)!;
        Assert.False(old.Timestamp.HasBackground);
        Assert.False(old.Text.HasBackground);
        Assert.Equal(40, old.Timestamp.Size);
    }

    [Fact]
    public void ColorAndOpacityAreKeptForEachBlock()
    {
        var settings = new OverlaySettings();
        settings.Timestamp.Background = true;
        settings.Timestamp.BackgroundColor = "#1a2B3c";
        settings.Timestamp.BackgroundOpacity = 65;
        settings.Timestamp.BackgroundTopBottom = 0;
        settings.Timestamp.BackgroundSides = 31;
        var back = JsonSerializer.Deserialize<OverlaySettings>(JsonSerializer.Serialize(settings, Json), Json)!;
        Assert.True(back.Timestamp.HasBackground);
        Assert.Equal("#1A2B3C", back.Timestamp.BackgroundColor);
        Assert.Equal(65, back.Timestamp.BackgroundOpacity);
        Assert.Equal((0, 31), (back.Timestamp.BackgroundTopBottom, back.Timestamp.BackgroundSides));
        Assert.False(back.Text.HasBackground);
    }

    [Theory]
    [InlineData(65, "0.65")]
    [InlineData(5, "0.05")]
    [InlineData(100, "1")]
    public void FfmpegGetsTheColorAndTheOpacity(int percent, string expected)
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            // (a comma instead of a point would end the option early)
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var text = new TextOverlay { Background = true, BackgroundColor = "#102030", BackgroundOpacity = percent };
            Assert.Equal([("box", "1"), ("boxcolor", $"0x102030@{expected}"), ("boxborderw", "4|8")], text.FfmpegBackground(1080));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void AClearBackgroundIsNone()
    {
        var text = new TextOverlay { Background = true, BackgroundOpacity = 0 };
        Assert.False(text.HasBackground);
        Assert.Empty(text.FfmpegBackground(1080));
    }

    [Theory]
    [InlineData(3, 10, 2, 1080, 12, 5)]
    [InlineData(3, 10, 2, 2160, 22, 8)] // the text is twice as big in pixels on a 4K picture, so its background's edge is too
    [InlineData(3, 10, 2, 480, 6, 3)]
    [InlineData(0, 0, 2, 1080, 2, 2)] // right to the outline
    [InlineData(0, 0, 0, 1080, 0, 0)] // right to the letters
    [InlineData(0, 25, 0, 1080, 25, 0)] // each way on its own
    public void TopAndBottomAndSidesAreSetApart(int topBottom, int sides, int outline, double height, int x, int y)
    {
        var text = new TextOverlay { Background = true, OutlineWidth = outline, BackgroundTopBottom = topBottom, BackgroundSides = sides };
        Assert.Equal((x, y), text.MarginPixels(height));
        Assert.Equal(("boxborderw", $"{y}|{x}"), text.FfmpegBackground(height)[^1]);
        Assert.Equal(topBottom + outline, text.BackgroundReach);
    }

    [Fact]
    public void ItsSizeStaysInRange()
    {
        var text = new TextOverlay { BackgroundTopBottom = -4, BackgroundSides = 900 };
        Assert.Equal((0, 100), (text.BackgroundTopBottom, text.BackgroundSides));
    }

    [Fact]
    public void TheOutlineSwitchKeepsItsThickness()
    {
        var text = new TextOverlay { OutlineWidth = 5 };
        Assert.True(text.HasOutline);
        text.HasOutline = false;
        Assert.Equal(0, text.OutlineWidth);
        text.OutlineThickness = 4; // (the slider doesn't turn it on)
        Assert.False(text.HasOutline);
        text.HasOutline = true;
        Assert.Equal(4, text.OutlineWidth);
        text.OutlineThickness = 0; // (nor off)
        Assert.Equal(1, text.OutlineWidth);
    }

    [Fact]
    public void NoOutlineIsKeptAndItComesBackAtTheUsualThickness()
    {
        var settings = new OverlaySettings();
        settings.Text.HasOutline = false;
        var back = JsonSerializer.Deserialize<OverlaySettings>(JsonSerializer.Serialize(settings, Json), Json)!;
        Assert.False(back.Text.HasOutline);
        Assert.True(back.Timestamp.HasOutline);
        back.Text.HasOutline = true;
        Assert.Equal(2, back.Text.OutlineWidth);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(140, 100)]
    public void OpacityStaysBetweenClearAndSolid(int asked, int kept) =>
        Assert.Equal(kept, new TextOverlay { BackgroundOpacity = asked }.BackgroundOpacity);

    [Fact]
    public void AnUnreadableColorBecomesBlack() =>
        Assert.Equal("#000000", new TextOverlay { BackgroundColor = "red;box=0" }.BackgroundColor);

    [Fact]
    public void ChangingItTellsTheOverlay()
    {
        var settings = new OverlaySettings();
        int changes = 0;
        settings.Changed += () => changes++;
        settings.Text.Background = true;
        settings.Text.BackgroundColor = "#FF0000";
        settings.Text.BackgroundOpacity = 80;
        settings.Text.BackgroundTopBottom = 9;
        settings.Text.BackgroundSides = 9;
        settings.Text.HasOutline = false;
        Assert.True(changes >= 6);
    }
}
