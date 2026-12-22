using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using RtspRecorder.Services.Onvif;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>What cameras answer when asked who's there.</summary>
public class OnvifDiscoveryTests
{
    private static readonly IPAddress Camera = IPAddress.Parse("192.0.2.20");

    private static byte[] Answer(string xaddrs, string scopes, string types = "dn:NetworkVideoTransmitter") => Encoding.UTF8.GetBytes(
        "<?xml version=\"1.0\"?><e:Envelope xmlns:e=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:d=\"http://schemas.xmlsoap.org/ws/2005/04/discovery\">" +
        "<e:Body><d:ProbeMatches><d:ProbeMatch><d:Types>" + types + "</d:Types><d:Scopes>" + scopes + "</d:Scopes><d:XAddrs>" + xaddrs +
        "</d:XAddrs></d:ProbeMatch></d:ProbeMatches></e:Body></e:Envelope>");

    [Fact]
    public void ReadsNameModelAndAddress()
    {
        var c = OnvifDiscovery.Read(Answer("http://192.0.2.20:8000/onvif/device_service",
            "onvif://www.onvif.org/type/ptz onvif://www.onvif.org/name/Front%20Door onvif://www.onvif.org/hardware/XY-100"), Camera)!;
        Assert.Equal(("Front Door", "XY-100", "192.0.2.20"), (c.Name, c.Model, c.Host));
        Assert.Equal("http://192.0.2.20:8000/onvif/device_service", c.Service.ToString());
    }

    [Fact]
    public void NeverGoesToAnotherAddressThanTheOneThatAnswered()
    {
        var c = OnvifDiscovery.Read(Answer("http://user:pw@example.com/onvif/device_service", "onvif://www.onvif.org/name/x"), Camera)!;
        Assert.Equal("http://192.0.2.20/onvif/device_service", c.Service.ToString());
    }

    [Fact]
    public void PrefersPlainHttpAndItsOwnAddress()
    {
        var c = OnvifDiscovery.Read(Answer("https://192.0.2.20/onvif/a http://198.51.100.9:81/onvif/b http://192.0.2.20:82/onvif/c", "onvif://www.onvif.org/name/x"), Camera)!;
        Assert.Equal("http://192.0.2.20:82/onvif/c", c.Service.ToString());
    }

    [Theory]
    [InlineData("http://192.0.2.20:5357/abc", "ldap:///printers", "wprt:PrintDeviceType")] // a printer
    [InlineData("ftp://192.0.2.20/onvif", "onvif://www.onvif.org/name/x", "dn:NetworkVideoTransmitter")]
    [InlineData("", "onvif://www.onvif.org/name/x", "dn:NetworkVideoTransmitter")]
    public void LeavesOutWhatIsNotACamera(string xaddrs, string scopes, string types) =>
        Assert.Null(OnvifDiscovery.Read(Answer(xaddrs, scopes, types), Camera));

    [Theory]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("<a><b></a>")]
    [InlineData("<!DOCTYPE a [<!ENTITY b \"c\">]><a>&b;</a>")] // (no DTDs)
    public void SurvivesNonsense(string text) => Assert.Null(OnvifDiscovery.Read(Encoding.UTF8.GetBytes(text), Camera));

    [Fact]
    public void WithoutANameItsModelOrJustCamera()
    {
        Assert.Equal(("XY 100", ""), Names("onvif://www.onvif.org/hardware/XY_100"));
        Assert.Equal(("Camera", ""), Names("onvif://www.onvif.org/type/ptz"));

        static (string, string) Names(string scopes)
        {
            var c = OnvifDiscovery.Read(Answer("http://192.0.2.20/onvif/device_service", scopes), Camera)!;
            return (c.Name, c.Model);
        }
    }

    [Fact]
    public void AsksInTheRightWords()
    {
        var probe = XDocument.Parse(Encoding.UTF8.GetString(OnvifDiscovery.Probe(Guid.Empty, video: true)));
        var types = probe.First("Types")!;
        Assert.Equal("dn:NetworkVideoTransmitter", types.Value);
        Assert.Equal("http://www.onvif.org/ver10/network/wsdl", types.GetNamespaceOfPrefix("dn")!.NamespaceName);
        Assert.Equal("http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe", probe.First("Action")!.Value);
        Assert.Equal("uuid:00000000-0000-0000-0000-000000000000", probe.First("MessageID")!.Value);
    }

    [Fact]
    public async Task FindsACameraOnThisPcOnce()
    {
        using var camera = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)camera.Client.LocalEndPoint!).Port;
        using var end = new CancellationTokenSource();
        var answering = Task.Run(async () =>
        {
            while (!end.IsCancellationRequested)
            {
                var asked = await camera.ReceiveAsync(end.Token);
                await camera.SendAsync(Answer("http://127.0.0.1:80/onvif/device_service", "onvif://www.onvif.org/name/Test"), asked.RemoteEndPoint, end.Token);
            }
        });
        var found = new List<FoundCamera>();
        await OnvifDiscovery.FindAsync(TimeSpan.FromSeconds(1.2), found.Add, $"127.0.0.1:{port}", CancellationToken.None);
        Assert.Equal("Test", Assert.Single(found).Name);
        Assert.Equal("Test", (await OnvifDiscovery.AskOneAsync(IPAddress.Loopback, TimeSpan.FromSeconds(3), CancellationToken.None, port))?.Name);
        end.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => answering);
    }

    [Theory]
    [InlineData("203.0.113.5:3702")] // (tests ask only this PC)
    [InlineData("nonsense")]
    public async Task ATestTargetElsewhereIsNotAsked(string target)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await OnvifDiscovery.FindAsync(TimeSpan.FromSeconds(5), _ => Assert.Fail("nothing to find"), target, CancellationToken.None);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2));
    }
}

/// <summary>Signing in and reading what a camera has, against a pretend one.</summary>
public class OnvifCameraTests
{
    [Fact]
    public void DigestIsAsTheStandardHasIt() =>
        // The example in ONVIF's Application Programmer's Guide
        Assert.Equal("tuOSpGlFlIXsozq4HFNeeGeFLEI=",
            Soap.Digest(Convert.FromBase64String("LKqI6G/AikKCQrN0zqZFlg=="), "2010-09-16T07:50:45Z", "userpassword"));

    [Theory]
    [InlineData("rtsp://192.0.2.20:554/stream1?a=1&b=2", "rtsp://cam:554/stream1?a=1&b=2")]
    [InlineData("rtsp://user:p@ss@10.0.0.9/live", "rtsp://cam/live")]
    [InlineData("RTSP://10.0.0.9", "rtsp://cam/")]
    [InlineData("rtsp://[2001:db8::1]:8554/x", "rtsp://cam:8554/x")]
    [InlineData("rtsp://10.0.0.9:99999/x", "rtsp://cam/x")]
    [InlineData("http://10.0.0.9/x", null)]
    [InlineData("file:///c:/x", null)]
    [InlineData("rtsp://10.0.0.9/a b", null)]
    [InlineData(null, null)]
    public void StreamsAreAtTheCameraItself(string? given, string? expected) => Assert.Equal(expected, OnvifCamera.StreamAt(given, "cam"));

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]  // only GetCapabilities (an older camera)
    [InlineData(false, true, false)]  // only the second media service
    [InlineData(false, false, true)]  // HTTP Digest instead of the message's own sign-in
    public async Task ReadsItsStreams(bool old, bool media2, bool httpDigest)
    {
        // (its clock is hours off: signing in has to go by the camera's)
        using var fake = new PretendCamera { Old = old, Media2 = media2, HttpDigest = httpDigest, Clock = TimeSpan.FromHours(-7) };
        using var camera = await OnvifCamera.OpenAsync(fake.Service, PretendCamera.User, PretendCamera.Password, default);
        var streams = await camera.StreamsAsync(default);
        Assert.Equal(["Main", "Sub"], streams.Select(s => s.Name));
        Assert.Equal(("H.265", 2560, 1440, 20d, true), (streams[0].Codec, streams[0].Width, streams[0].Height, streams[0].Fps, streams[0].CanMove));
        Assert.Equal("rtsp://127.0.0.1:554/main?x=1&y=2", streams[0].Url);
        Assert.False(streams[1].CanMove);
    }

    [Theory]
    [InlineData("", "", false)]
    [InlineData(PretendCamera.User, "wrong", false)]
    [InlineData(PretendCamera.User, "wrong", true)]
    public async Task SaysWhenItIsTheSignIn(string user, string password, bool httpDigest)
    {
        using var fake = new PretendCamera { HttpDigest = httpDigest };
        var ex = await Assert.ThrowsAsync<OnvifException>(async () =>
        {
            using var camera = await OnvifCamera.OpenAsync(fake.Service, user, password, default);
            await camera.StreamsAsync(default);
        });
        Assert.True(ex.SignIn);
        Assert.DoesNotContain("wrong", ex.Message);
        Assert.DoesNotContain(fake.Asked, a => a.Contains("wrong") || a.Contains("Basic")); // the password itself is never sent
    }

    [Fact]
    public async Task SaysWhenNothingAnswers()
    {
        var gone = new TcpListener(IPAddress.Loopback, 0);
        gone.Start();
        int port = ((IPEndPoint)gone.LocalEndpoint).Port;
        gone.Stop();
        var ex = await Assert.ThrowsAsync<OnvifException>(() => OnvifCamera.OpenAsync(new Uri($"http://127.0.0.1:{port}/onvif/device_service"), "", "", default));
        Assert.True(ex.Unreachable);
        Assert.False(await OnvifCamera.IsThereAsync(new Uri($"http://127.0.0.1:{port}/onvif/device_service"), default));
    }

    [Fact]
    public async Task KnowsWhatItCanDoAndMovesIt()
    {
        using var fake = new PretendCamera();
        using var camera = await OnvifCamera.OpenAsync(fake.Service, PretendCamera.User, PretendCamera.Password, default);
        var can = await camera.PtzAsync(default);
        Assert.Equal((true, true, true), (can!.PanTilt, can.Zoom, can.Home));
        Assert.Equal([new PtzPreset("1", "Gate"), new PtzPreset("2", "Position 2")], can.Presets);

        fake.Asked.Clear();
        await camera.MoveAsync(CameraMove.Of(-1, 0.5, 0), TimeSpan.FromSeconds(90), default);
        await camera.StopAsync(default);
        await camera.GoToAsync("1", default);
        await camera.GoToAsync(null, default);
        Assert.Collection(fake.Asked,
            m =>
            {
                Assert.Contains("ContinuousMove", m);
                Assert.Contains("x=\"-100\" y=\"50\"", m); // (this one's speeds go from -100 to 100)
                Assert.Contains("PT10S</", m);             // (and it stops by itself after 10 s at most)
            },
            m => Assert.Contains("Stop", m),
            m => Assert.Contains("PresetToken>1</", m),
            m => Assert.Contains("GotoHomePosition", m));
    }

    [Fact]
    public async Task ACameraThatCannotMoveSaysNothingAboutIt()
    {
        using var fake = new PretendCamera { CanMove = false };
        using var camera = await OnvifCamera.OpenAsync(fake.Service, PretendCamera.User, PretendCamera.Password, default);
        Assert.Null(await camera.PtzAsync(default));
        Assert.All(await camera.StreamsAsync(default), s => Assert.False(s.CanMove));
    }

    [Theory]
    [InlineData(5, -3, double.NaN, 1, -1, 0)]
    [InlineData(0.333333, 0, 0, 0.33, 0, 0)]
    public void SpeedsStayInRange(double p, double t, double z, double p2, double t2, double z2) =>
        Assert.Equal(new CameraMove(p2, t2, z2), CameraMove.Of(p, t, z));
}

/// <summary>Holding a button to move the camera: it must always stop.</summary>
public class CameraMoverTests
{
    private static readonly CameraMover.Timing Quick = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(300));
    private static readonly CameraMove Left = new(-1, 0, 0), Up = new(0, 1, 0);

    private readonly List<string> _sent = [];
    private int _failMoves, _failStops;

    private CameraMover Mover(int answerMs = 5) => new(async (move, ct) =>
    {
        lock (_sent) _sent.Add(move == Left ? "left" : "up");
        await Task.Delay(answerMs, ct);
        if (_failMoves-- > 0) throw new OnvifException("no");
    }, async ct =>
    {
        lock (_sent) _sent.Add("stop");
        await Task.Delay(answerMs, ct);
        if (_failStops-- > 0) throw new OnvifException("not now", unreachable: true);
    }, Quick);

    private string[] Sent
    {
        get { lock (_sent) return [.. _sent]; }
    }

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 200 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    [Fact]
    public async Task ATapMovesThenStops()
    {
        using var mover = Mover();
        _ = mover.MoveAsync(Left);
        Assert.Null(await mover.StopAsync());
        Assert.Equal(["left", "stop"], Sent);
        Assert.False(mover.Moving);
    }

    [Fact]
    public async Task HoldingKeepsItMovingUntilLetGo()
    {
        using var mover = Mover();
        for (int i = 0; i < 8; i++)
        {
            _ = mover.MoveAsync(Left);
            await Task.Delay(100);
        }
        Assert.True(mover.Moving);
        await mover.StopAsync();
        Assert.InRange(Sent.Count(s => s == "left"), 3, 12);
        Assert.Equal(("stop", 1), (Sent[^1], Sent.Count(s => s == "stop")));
    }

    [Fact]
    public async Task WhenNobodySaysAnythingItStops()
    {
        using var mover = Mover();
        await mover.MoveAsync(Left); // (the page is gone: no word that it was let go)
        await Until(() => Sent[^1] == "stop");
        await Task.Delay(500);
        Assert.Single(Sent, s => s == "stop"); // and it stays stopped
    }

    [Fact]
    public async Task ANewDirectionGoesOutAtOnce()
    {
        using var mover = Mover();
        await mover.MoveAsync(Left);
        await mover.MoveAsync(Up);
        await mover.StopAsync();
        Assert.Equal(["left", "up", "stop"], Sent);
    }

    [Fact]
    public async Task AStopThatFailsIsTriedAgain()
    {
        _failStops = 2;
        using var mover = Mover();
        await mover.MoveAsync(Left);
        Assert.Null(await mover.StopAsync());
        Assert.Equal(["left", "stop", "stop", "stop"], Sent);
    }

    [Fact]
    public async Task AMoveThatFailsIsStoppedToo()
    {
        _failMoves = 1; // (it may have got the move, and only the answer went missing)
        using var mover = Mover();
        Assert.Equal("no", await mover.MoveAsync(Left));
        await mover.StopAsync();
        Assert.Equal("stop", Sent[^1]);
    }

    [Fact]
    public async Task ClosingStopsItEvenHalfwayThroughAMove()
    {
        var mover = Mover(answerMs: 300);
        _ = mover.MoveAsync(Left);
        await Until(() => Sent.Length == 1);
        await mover.EndAsync();
        Assert.Equal(["left", "stop"], Sent);
        Assert.Null(await mover.MoveAsync(Up)); // (too late: nothing happens)
        Assert.Equal(2, Sent.Length);
    }

    [Fact]
    public async Task WordOfAPressThatArrivesAfterItWasLetGoIsIgnored()
    {
        using var mover = Mover();
        await mover.MoveAsync(Left, "a");
        await mover.StopAsync("a");
        await mover.MoveAsync(Left, "a"); // (it was held up on the network)
        Assert.Equal(["left", "stop"], Sent);
        await mover.MoveAsync(Up, "c");
        Assert.Equal(["left", "stop", "up"], Sent);
    }

    [Fact]
    public async Task AQuickTapCountsEvenWhenLettingGoArrivesFirst()
    {
        using var mover = Mover();
        await mover.StopAsync("a");
        Assert.Empty(Sent);
        await mover.MoveAsync(Up, "a");
        Assert.Equal(["up", "stop"], Sent);
        await mover.MoveAsync(Up, "a"); // (only once)
        Assert.Equal(["up", "stop"], Sent);
        Assert.False(mover.Moving);
        await mover.StopAsync("b");
        await Task.Delay(500);
        await mover.MoveAsync(Up, "b"); // (too late to mean anything)
        await mover.StopAsync("c");
        await mover.MoveAsync(Left, "d");
        await mover.MoveAsync(Up, "c"); // (someone is moving it now)
        Assert.Equal(["up", "stop", "left"], Sent);
    }

    [Fact]
    public async Task AQuickTapCountsAfterAPressThatNobodyEnded()
    {
        using var mover = Mover();
        await mover.MoveAsync(Left, "gone"); // (the app or the network went away)
        await Until(() => Sent.Contains("stop"));
        int before = Sent.Length;
        await mover.StopAsync("a");
        await mover.MoveAsync(Up, "a");
        Assert.Equal(["up", "stop"], Sent[before..]);
    }

    [Fact]
    public async Task TheNewestPressCounts()
    {
        using var mover = Mover();
        await mover.MoveAsync(Left, "one");
        await mover.MoveAsync(Up, "two");
        await mover.MoveAsync(Left, "one"); // still held, but someone else has taken over
        await mover.StopAsync("one");       // letting go of it doesn't stop the other's
        Assert.True(mover.Moving);
        Assert.Equal(["left", "up"], Sent);
        await mover.StopAsync("two");
        Assert.Equal(["left", "up", "stop"], Sent);
    }

    [Fact]
    public async Task AStopWithNothingMovingSendsNothing()
    {
        using var mover = Mover();
        Assert.Null(await mover.StopAsync());
        Assert.Empty(Sent);
    }
}

/// <summary>A pretend ONVIF camera on this PC, that checks signing in as a real one does.</summary>
internal sealed class PretendCamera : IDisposable
{
    public const string User = "tester", Password = "example-pass";
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _end = new();

    public PretendCamera()
    {
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public bool Old { get; init; }
    public bool Media2 { get; init; }
    public bool HttpDigest { get; init; }
    public bool CanMove { get; init; } = true;
    public TimeSpan Clock { get; init; }
    public List<string> Asked { get; } = [];

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public Uri Service => new($"http://127.0.0.1:{Port}/onvif/device_service");

    public void Dispose()
    {
        _end.Cancel();
        _listener.Stop();
    }

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync(_end.Token);
                var stream = client.GetStream();
                var data = new List<byte>();
                var buffer = new byte[8192];
                int end, length = 0;
                string head = "";
                while (true)
                {
                    int n = await stream.ReadAsync(buffer, _end.Token);
                    if (n == 0) break;
                    data.AddRange(buffer.AsSpan(0, n));
                    var text = Encoding.Latin1.GetString([.. data]);
                    end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (end < 0) continue;
                    head = text[..end];
                    length = int.Parse(Header(head, "Content-Length") ?? "0", CultureInfo.InvariantCulture);
                    if (data.Count >= end + 4 + length) break;
                }
                if (head.Length == 0) continue;
                var body = Encoding.UTF8.GetString([.. data.TakeLast(length)]);
                Asked.Add(head[head.IndexOf('\n')..] + body);
                var (status, extra, answer) = Answer(head, XDocument.Parse(body));
                var bytes = Encoding.UTF8.GetBytes(answer);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status}\r\n{extra}Content-Type: application/soap+xml\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n"), _end.Token);
                await stream.WriteAsync(bytes, _end.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
            // Done.
        }
    }

    private static string? Header(string head, string name) => head.Split("\r\n")
        .FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();

    private static string Envelope(string body) =>
        "<?xml version=\"1.0\"?><SOAP-ENV:Envelope xmlns:SOAP-ENV=\"http://www.w3.org/2003/05/soap-envelope\" xmlns:tt=\"http://www.onvif.org/ver10/schema\">" +
        $"<SOAP-ENV:Body>{body}</SOAP-ENV:Body></SOAP-ENV:Envelope>";

    private static (string, string, string) Fault(string code, string reason) => ("400 Bad Request", "", Envelope(
        $"<SOAP-ENV:Fault><SOAP-ENV:Code><SOAP-ENV:Value>SOAP-ENV:Sender</SOAP-ENV:Value><SOAP-ENV:Subcode><SOAP-ENV:Value>ter:{code}</SOAP-ENV:Value></SOAP-ENV:Subcode></SOAP-ENV:Code>" +
        $"<SOAP-ENV:Reason><SOAP-ENV:Text>{reason}</SOAP-ENV:Text></SOAP-ENV:Reason></SOAP-ENV:Fault>"));

    private (string Status, string Extra, string Body) Answer(string head, XDocument asked)
    {
        var what = asked.First("Body")!.Elements().First();
        var name = what.Name.LocalName;
        var time = DateTime.UtcNow + Clock;
        if (name == "GetSystemDateAndTime")
            return Ok($"<SystemDateAndTime><tt:UTCDateTime><tt:Time><tt:Hour>{time.Hour}</tt:Hour><tt:Minute>{time.Minute}</tt:Minute><tt:Second>{time.Second}</tt:Second></tt:Time>" +
                      $"<tt:Date><tt:Year>{time.Year}</tt:Year><tt:Month>{time.Month}</tt:Month><tt:Day>{time.Day}</tt:Day></tt:Date></tt:UTCDateTime></SystemDateAndTime>");
        if (HttpDigest)
        {
            if (!HttpDigestRight(Header(head, "Authorization")))
                return ("401 Unauthorized", "WWW-Authenticate: Digest realm=\"cam\", nonce=\"abc123\", qop=\"auth\"\r\n", "");
        }
        else if (!TokenRight(asked, time))
        {
            return Fault("NotAuthorized", "Sender not Authorized");
        }

        var at = $"http://10.1.2.3:{Port}/onvif/"; // (what it thinks its address is)
        string Service(string ns, string path) => $"<Service><Namespace>{ns}</Namespace><XAddr>{at}{path}</XAddr></Service>";
        string ptz = !CanMove ? "" : "<tt:PTZConfiguration token=\"ptz0\"><tt:Name>p</tt:Name><tt:NodeToken>node0</tt:NodeToken></tt:PTZConfiguration>";
        string Video(string tag, string codec, int w, int h, int fps) =>
            $"<tt:{tag} token=\"v\"><tt:Encoding>{codec}</tt:Encoding><tt:Resolution><tt:Width>{w}</tt:Width><tt:Height>{h}</tt:Height></tt:Resolution><tt:RateControl><tt:FrameRateLimit>{fps}</tt:FrameRateLimit></tt:RateControl></tt:{tag}>";
        switch (name)
        {
            case "GetServices" when Old:
                return Fault("ActionNotSupported", "Not implemented");
            case "GetServices":
                return Ok(Service("http://www.onvif.org/ver10/device/wsdl", "device_service") +
                          Service(Media2 ? "http://www.onvif.org/ver20/media/wsdl" : "http://www.onvif.org/ver10/media/wsdl", "media") +
                          Service("http://www.onvif.org/ver20/ptz/wsdl", "ptz"));
            case "GetCapabilities":
                return Ok($"<Capabilities><tt:Device><tt:XAddr>{at}device_service</tt:XAddr></tt:Device><tt:Media><tt:XAddr>{at}media</tt:XAddr></tt:Media><tt:PTZ><tt:XAddr>{at}ptz</tt:XAddr></tt:PTZ></Capabilities>");
            case "GetProfiles" when Media2:
                return Ok("<Profiles token=\"sub\"><Name>Sub</Name><Configurations>" + Video("VideoEncoder", "H264", 640, 360, 10) + "</Configurations></Profiles>" +
                          "<Profiles token=\"main\"><Name>Main</Name><Configurations>" + Video("VideoEncoder", "H265", 2560, 1440, 20) + ptz.Replace("PTZConfiguration", "PTZ") + "</Configurations></Profiles>");
            case "GetProfiles":
                return Ok("<Profiles token=\"sub\"><tt:Name>Sub</tt:Name>" + Video("VideoEncoderConfiguration", "H264", 640, 360, 10) + "</Profiles>" +
                          "<Profiles token=\"sound\"><tt:Name>Sound</tt:Name></Profiles>" +
                          "<Profiles token=\"main\"><tt:Name>Main</tt:Name>" + Video("VideoEncoderConfiguration", "H265", 2560, 1440, 20) + ptz + "</Profiles>");
            case "GetStreamUri":
                var uri = $"rtsp://10.1.2.3:554/{what.First("ProfileToken")!.Value}?x=1&amp;y=2";
                return Ok(Media2 ? $"<Uri>{uri}</Uri>" : $"<MediaUri><tt:Uri>{uri}</tt:Uri></MediaUri>");
            case "GetConfigurationOptions":
                static string R(string axis) => $"<tt:{axis}><tt:Min>-100</tt:Min><tt:Max>100</tt:Max></tt:{axis}>";
                return Ok("<PTZConfigurationOptions><tt:Spaces><tt:ContinuousPanTiltVelocitySpace>" + R("XRange") + R("YRange") +
                          "</tt:ContinuousPanTiltVelocitySpace><tt:ContinuousZoomVelocitySpace>" + R("XRange") +
                          "</tt:ContinuousZoomVelocitySpace></tt:Spaces><tt:PTZTimeout><tt:Min>PT1S</tt:Min><tt:Max>PT10S</tt:Max></tt:PTZTimeout></PTZConfigurationOptions>");
            case "GetNode":
                return Ok("<PTZNode token=\"node0\"><tt:HomeSupported>true</tt:HomeSupported></PTZNode>");
            case "GetPresets":
                return Ok("<Preset token=\"1\"><tt:Name>Gate</tt:Name></Preset><Preset token=\"2\"/>");
            case "ContinuousMove" or "Stop" or "GotoPreset" or "GotoHomePosition":
                return Ok("");
            default:
                return Fault("ActionNotSupported", "Not implemented");
        }

        (string, string, string) Ok(string inner) => ("200 OK", "", Envelope($"<{name}Response>{inner}</{name}Response>"));
    }

    // As cameras check it: the right digest, and made (by the camera's own clock) just now
    private static bool TokenRight(XDocument asked, DateTime time)
    {
        if (asked.First("UsernameToken") is not { } token || token.First("Username")!.Value != User) return false;
        var created = token.First("Created")!.Value;
        var made = DateTime.Parse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
        var right = Convert.ToBase64String(SHA1.HashData(
            [.. Convert.FromBase64String(token.First("Nonce")!.Value), .. Encoding.UTF8.GetBytes(created + Password)]));
        return token.First("Password")!.Value == right && Math.Abs((made - time).TotalSeconds) < 5;
    }

    private static bool HttpDigestRight(string? header)
    {
        if (header?.StartsWith("Digest ", StringComparison.Ordinal) != true) return false;
        var v = header[7..].Split(',').Select(p => p.Trim().Split('=', 2)).ToDictionary(p => p[0], p => p[1].Trim('"'));
        static string Md5(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));
        return v["username"] == User && v["response"] ==
            Md5($"{Md5($"{User}:cam:{Password}")}:abc123:{v["nc"]}:{v["cnonce"]}:auth:{Md5($"POST:{v["uri"]}")}");
    }
}

/// <summary>The camera being watched: found by itself at the stream's address, and moved.</summary>
public class CameraControlTests
{
    private readonly List<string> _log = [];

    private CameraControl Control() => new(text => { lock (_log) _log.Add(text); });

    private static async Task Until(Func<bool> done)
    {
        for (int i = 0; i < 250 && !done(); i++) await Task.Delay(20);
        Assert.True(done());
    }

    [Fact]
    public async Task GetsReadyAndMoves()
    {
        using var fake = new PretendCamera();
        using var control = Control();
        (Uri, bool)? remembered = null;
        control.ServiceFound += (service, can) => remembered = (service, can);
        control.Use("127.0.0.1", PretendCamera.User, PretendCamera.Password, fake.Service.ToString());
        await Until(() => control.Can != null);
        Assert.Equal((fake.Service, true), remembered);
        Assert.Null(await control.MoveAsync(CameraMove.Of(1, 0, 0), "a"));
        Assert.Null(await control.StopAsync("a"));
        Assert.Null(await control.GoToAsync("1"));
        Assert.Null(await control.GoToAsync(null));
        Assert.NotNull(await control.GoToAsync("not one of its own"));
        Assert.Equal(["ContinuousMove", "Stop", "GotoPreset", "GotoHomePosition"], fake.Asked.TakeLast(4).Select(a =>
            new[] { "ContinuousMove", "Stop", "GotoPreset", "GotoHomePosition" }.First(a.Contains)));
        Assert.Contains(_log, l => l.Contains("pan and tilt, zoom, 2 saved positions"));
        Assert.DoesNotContain(_log, l => l.Contains("Gate")); // (names people gave aren't logged)
    }

    [Fact]
    public async Task AWrongPasswordIsTriedOnlyOnce()
    {
        using var fake = new PretendCamera();
        using var control = Control();
        for (int i = 0; i < 40; i++)
        {
            control.Use("127.0.0.1", PretendCamera.User, "wrong", fake.Service.ToString(), now: i % 5 == 0);
            await Task.Delay(20);
        }
        Assert.Null(control.Can);
        Assert.Single(fake.Asked, a => a.Contains("UsernameToken")); // (some cameras lock you out after a few)
        Assert.Single(_log);
        // Put right, it's tried again
        control.Use("127.0.0.1", PretendCamera.User, PretendCamera.Password, fake.Service.ToString());
        await Until(() => control.Can != null);
    }

    [Fact]
    public async Task AnotherCameraStopsTheOneThatWasMoving()
    {
        using var fake = new PretendCamera();
        using var control = Control();
        control.Use("127.0.0.1", PretendCamera.User, PretendCamera.Password, fake.Service.ToString());
        await Until(() => control.Can != null);
        await control.MoveAsync(CameraMove.Of(1, 0, 0), "a");
        control.Use(null, "", "", null);
        Assert.Null(control.Can);
        await Until(() => fake.Asked[^1].Contains("Stop"));
        Assert.NotNull(await control.MoveAsync(CameraMove.Of(1, 0, 0), "b"));
    }

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.31.0.9", true)]
    [InlineData("100.100.1.1", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("::ffff:192.168.1.5", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("203.0.113.7", false)]
    [InlineData("2001:db8::7", false)]
    public void KnowsWhatIsAtHome(string address, bool home) => Assert.Equal(home, CameraControl.IsHome(IPAddress.Parse(address)));
}
