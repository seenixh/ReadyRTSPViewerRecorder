using RtspRecorder.Services.Detection;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>Telling a camera that turns from things that move in front of it.</summary>
public class CameraMotionTests
{
    private const int W = 256, H = 144;

    // A made-up scene, larger than the picture: blocks of different greys ("buildings, cars"), the same each time
    private static readonly byte[,] Scene = MakeScene(1024, 640);

    private static byte[,] MakeScene(int w, int h)
    {
        var random = new Random(7);
        var scene = new byte[w, h];
        for (int x = 0; x < w; x++)
            for (int y = 0; y < h; y++) scene[x, y] = 110;
        for (int i = 0; i < 900; i++)
        {
            int bx = random.Next(w), by = random.Next(h), bw = random.Next(6, 60), bh = random.Next(6, 40);
            byte grey = (byte)random.Next(30, 220);
            for (int x = bx; x < Math.Min(w, bx + bw); x++)
                for (int y = by; y < Math.Min(h, by + bh); y++) scene[x, y] = grey;
        }
        return scene;
    }

    /// <summary>What the camera sees from there, <paramref name="zoom"/> times as large, with a little noise.</summary>
    private static byte[] View(double left, double top, double zoom = 1, int noise = 4, int seed = 1, int brighter = 0)
    {
        var random = new Random(seed);
        var picture = new byte[W * H];
        for (int y = 0; y < H; y++)
        {
            for (int x = 0; x < W; x++)
            {
                double sx = left + W / 2.0 + (x - W / 2.0) / zoom, sy = top + H / 2.0 + (y - H / 2.0) / zoom;
                picture[y * W + x] = (byte)Math.Clamp(Scene[(int)sx, (int)sy] + brighter + random.Next(-noise, noise + 1), 0, 255);
            }
        }
        return picture;
    }

    private static bool Moved(byte[] before, byte[] now) => CameraMotion.Between(before, now, W, H);

    [Theory]
    [InlineData(2, 0)]     // slowly
    [InlineData(-3, 0)]
    [InlineData(0, 2)]
    [InlineData(12, 0)]    // faster
    [InlineData(0, -10)]
    [InlineData(-20, 8)]
    [InlineData(150, 0)]   // so fast nothing is where it was
    public void SeesTheCameraTurn(int dx, int dy) => Assert.True(Moved(View(300, 200), View(300 + dx, 200 + dy, seed: 2)));

    [Theory]
    [InlineData(1.06)]
    [InlineData(1.15)]
    [InlineData(0.9)]
    public void SeesTheCameraZoom(double zoom) => Assert.True(Moved(View(300, 200), View(300, 200, zoom, seed: 2)));

    [Theory]
    [InlineData(4, 0)]
    [InlineData(40, 0)]    // snow, or a noisy night
    [InlineData(4, 50)]    // a light goes on
    [InlineData(4, -40)]
    public void AStillCameraIsStill(int noise, int brighter) =>
        Assert.False(Moved(View(300, 200, noise: noise), View(300, 200, noise: noise, seed: 2, brighter: brighter)));

    [Fact]
    public void SomethingDrivingThroughIsNotTheCamera()
    {
        var before = View(300, 200);
        for (int at = -60; at < W; at += 12)
        {
            var now = View(300, 200, seed: 3);
            var then = (byte[])before.Clone();
            Car(then, at);
            Car(now, at + 12);
            Assert.False(Moved(then, now));
        }

        // A quarter of the picture's width, with a pattern of its own
        static void Car(byte[] picture, int left)
        {
            for (int y = 50; y < 110; y++)
                for (int x = Math.Max(0, left); x < Math.Min(W, left + 64); x++)
                    picture[y * W + x] = (byte)(40 + (x - left) / 8 % 2 * 120 + y / 10 % 2 * 40);
        }
    }

    [Fact]
    public void ThePlainAndTheTinySayNothing()
    {
        Assert.False(Moved(new byte[W * H], new byte[W * H]));
        Assert.False(CameraMotion.Between(new byte[100], new byte[100], 10, 10));
    }
}

/// <summary>The camera an address names, and the sign-in in it.</summary>
public class RtspUrlPartsTests
{
    [Theory]
    [InlineData("rtsp://192.0.2.20:554/stream1", "192.0.2.20", "", "")]
    [InlineData("rtsp://user:pw@192.0.2.20/stream1", "192.0.2.20", "user", "pw")]
    [InlineData("rtsp://us%40er:p%3Aw@cam:8554", "cam", "us@er", "p:w")]
    [InlineData("rtsp://user@cam/x?a=b@c", "cam", "user", "")]
    [InlineData("rtsp://a:b@[2001:db8::1]:554/x", "[2001:db8::1]", "a", "b")]
    public void AreRead(string url, string host, string user, string password) =>
        Assert.Equal((host, user, password), RtspRecorder.Services.RtspUrl.Parts(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rtsp://")]
    [InlineData("no address")]
    public void OrThereAreNone(string? url) => Assert.Null(RtspRecorder.Services.RtspUrl.Parts(url));

    [Fact]
    public void AreWhatWithCredentialsPutIn() => Assert.Equal(("cam", "na me", "p@s:s/#%"),
        RtspRecorder.Services.RtspUrl.Parts(RtspRecorder.Services.RtspUrl.WithCredentials("rtsp://cam:554/x", "na me", "p@s:s/#%")));
}
