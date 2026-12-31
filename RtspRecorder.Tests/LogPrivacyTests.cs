using RtspRecorder.Services;
using Xunit;

namespace RtspRecorder.Tests;

/// <summary>
/// The log must keep no personal details: what's masked, and what must stay as it is (times, versions, FFmpeg's and
/// C++'s own text), so a report still says what happened. Addresses and names here are examples.
/// </summary>
public class LogPrivacyTests
{
    // ------------------------------------------------------------------ masked

    [Theory]
    [InlineData("Web access: signed in from 192.168.0.25.", "192.168.0.25")]                       // end of a sentence
    [InlineData("Web access: ::ffff:10.0.0.42 downloaded a clip", "10.0.0.42")]                    // IPv4 over IPv6
    [InlineData("Camera at 172.16.5.9 didn't answer", "172.16.5.9")]
    [InlineData("Connecting to [2001:db8::8a2e:370:7334]:8000", "2001:db8::8a2e")]                  // IPv6 in brackets
    [InlineData("Listening on fe80::1c2b:3a4d:5e6f:7a8b%12 now", "fe80::1c2b")]                    // IPv6, no brackets
    [InlineData("From 2001:db8:85a3:0:0:8a2e:370:7334, a browser", "2001:db8:85a3")]               // all eight groups
    public void Masks_ip_addresses(string line, string secret)
    {
        var masked = LogPrivacy.Scrub(line);
        Assert.DoesNotContain(secret, masked);
        Assert.Contains(LogPrivacy.IpMark, masked);
    }

    [Fact]
    public void Masks_the_login_and_address_of_a_camera()
    {
        var masked = LogPrivacy.Scrub("Opening rtsp://admin:hunter2@192.168.0.30:554/stream1");
        Assert.DoesNotContain("admin", masked);
        Assert.DoesNotContain("hunter2", masked);
        Assert.DoesNotContain("192.168.0.30", masked);
        Assert.Contains(LogPrivacy.LoginMark, masked);
    }

    [Fact]
    public void Masks_a_camera_name_in_an_address()
    {
        var masked = LogPrivacy.Scrub("Opening rtsp://frontdoor-cam.lan:554/stream");
        Assert.DoesNotContain("frontdoor-cam", masked);
        Assert.Contains(LogPrivacy.HostMark, masked);
    }

    [Fact]
    public void Masks_a_private_host_wherever_it_comes_up()
    {
        LogPrivacy.AddPrivateHost("http://garage-camera-test:554/live");
        var masked = LogPrivacy.Scrub("Can't reach garage-camera-test (timed out)");
        Assert.DoesNotContain("garage-camera-test", masked);
    }

    [Fact]
    public void Masks_a_private_word()
    {
        LogPrivacy.AddPrivateWord("Exampleville", LogPrivacy.PlaceMark);
        Assert.Equal("Weather for <place>: 4 °C", LogPrivacy.Scrub("Weather for Exampleville: 4 °C"));
    }

    [Fact]
    public void Masks_email_addresses() =>
        Assert.Equal("Alerts go to <email>.", LogPrivacy.Scrub("Alerts go to someone@example.com."));

    [Fact]
    public void Leaves_a_function_in_Setups_log() // (it isn't an email address)
        => Assert.Equal("Function and DLL name: CreateMutexW@kernel32.dll", LogPrivacy.Scrub("Function and DLL name: CreateMutexW@kernel32.dll"));

    [Theory]
    [InlineData(@"Saved C:\Users\SomeoneElse\Videos\cam.mp4", @"Saved C:\Users\<user>\Videos\cam.mp4")]
    [InlineData("-i C\\:/Users/SomeoneElse/Videos/x.mp4", "-i C\\:/Users/<user>/Videos/x.mp4")]  // FFmpeg's way
    [InlineData(@"C:\Users\Public\Videos stays", @"C:\Users\Public\Videos stays")]
    public void Masks_other_home_folders(string line, string expected) =>
        Assert.Equal(expected, LogPrivacy.Scrub(line));

    [Fact]
    public void Masks_this_users_home_folder_and_name()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var masked = LogPrivacy.Scrub($@"Recordings: {home}\Videos\RTSP (user {Environment.UserName})");
        Assert.StartsWith(@"Recordings: %USERPROFILE%\Videos\RTSP", masked);
        if (Environment.UserName.Length >= 3) Assert.DoesNotContain(Environment.UserName, masked, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Masks_this_pcs_name()
    {
        if (Environment.MachineName.Length < 3) return;
        var masked = LogPrivacy.Scrub($"Web page: http://{Environment.MachineName}:8080/");
        Assert.DoesNotContain(Environment.MachineName, masked, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Weather: https://api.open-meteo.com/v1/forecast?latitude=40.71&longitude=-74.01")]
    [InlineData("Place found at 40.7128, -74.0060")]
    public void Masks_locations(string line)
    {
        var masked = LogPrivacy.Scrub(line);
        Assert.DoesNotContain("40.71", masked);
        Assert.DoesNotContain("74.01", masked);
    }

    // ------------------------------------------------------------------ kept as they are

    [Theory]
    [InlineData("Ready RTSP Viewer/Recorder 1.14.0 on Windows 10.0.26300")]
    [InlineData("Loaded System.Private.CoreLib, Version=10.0.0.0, Culture=neutral")]
    [InlineData("Recording started at 10:51:34, the next file at 4:31:30 AM.")]
    [InlineData("Stream #0:0: Video: h264 (High), yuv420p, 1920x1080, 15 fps")]
    [InlineData("frame=  450 fps= 15 time=00:00:30.00 bitrate=2048.0kbits/s speed=1.0x")]
    [InlineData("Preview: http://127.0.0.1:18765/stream and http://localhost:8080/")]
    [InlineData("Web page on [::1]:8080 and ::1")]
    [InlineData("Update: https://github.com/releases/latest")]
    [InlineData("std::chrono::steady_clock failed with 0x80004005")]
    [InlineData("camera_2026-12-14_10-51-34.mp4 is 512.5 MB")]
    [InlineData("Detection: person 0.87 at 12.5 s")]
    public void Keeps_what_isnt_personal(string line) =>
        Assert.Equal(line, LogPrivacy.Scrub(line));

    [Fact]
    public void Never_throws_or_loses_an_empty_line()
    {
        Assert.Equal("", LogPrivacy.Scrub(""));
        Assert.Equal("   ", LogPrivacy.Scrub("   "));
    }
}
