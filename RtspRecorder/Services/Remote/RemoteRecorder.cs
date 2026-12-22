using System.Collections.ObjectModel;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Input;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspRecorder.Services.Detection;
using RtspRecorder.Services.Onvif;
using RtspRecorder.Services.Web;

namespace RtspRecorder.Services.Remote;

/// <summary>
/// The viewer app's view of the recording PC: its live picture, recordings and what was found in them, read through
/// its web page's API and kept up to date in the background. Used on the UI thread (except the
/// <see cref="IDetectionView"/> reads, which may come from any thread).
/// </summary>
internal sealed class RemoteRecorder : IViewerHost, IDetectionView, IDisposable
{
    private static readonly TimeSpan StatusEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StatusEveryWhileUnreachable = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SessionEveryWhileRecording = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NewMediaKeyAfter = TimeSpan.FromHours(1);
    private const int MostFilesListed = 2000;

    private readonly AppSettings _settings;
    private readonly RecorderClient _client;
    private readonly string _password;
    private DateTime _signInTriedAt = DateTime.MinValue;
    private readonly LibVLC _libVlc;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _stop = new();

    private WebStatus? _status;
    private DateTime _statusAt = DateTime.MinValue;
    private TimeSpan _offset; // this PC's clock minus the recording PC's (only when they're more than 2 s apart)
    private string? _mediaKey;
    private DateTime _mediaKeyAt;
    private long _changes = long.MinValue;
    private bool _polling;
    private bool _pollAgain;
    private DateTime _sessionAt = DateTime.MinValue;
    private DateTime _listAt = DateTime.MinValue;
    private bool _listWanted = true;

    private readonly ObservableCollection<RecordingFile> _files = [];
    private List<RecordingFile> _session = [];
    private readonly Dictionary<string, RecordingFile> _known = new(StringComparer.OrdinalIgnoreCase);
    private volatile Dictionary<string, FileState> _states = new(StringComparer.OrdinalIgnoreCase);
    private List<(string Path, DateTime Start, DateTime End, long Size)> _all = [];
    private readonly HashSet<string> _toCheck = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What's known about one recording on the recording PC (times on this PC's clock).</summary>
    private sealed record FileState(string Check, IReadOnlyList<DetectedEvent>? Events, DateTime Start, DateTime End,
        long Size, bool Active, string Summary);

    internal sealed record MediaKeyAnswer(string Key, int Seconds);

    /// <param name="signedIn">The connect window just signed in with this client (no need to do it again).</param>
    public RemoteRecorder(AppSettings settings, RecorderClient client, LibVLC libVlc, string password, bool signedIn)
    {
        _settings = settings;
        _client = client;
        _password = password;
        if (signedIn) _signInTriedAt = DateTime.Now;
        _libVlc = libVlc; // the app's (it outlives a change of recording PC)
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Poll();
    }

    /// <summary>"192.168.1.20:8080".</summary>
    public string Address => _client.Address;

    /// <summary>Why the recording PC can't be watched right now (null: all well).</summary>
    public string? Problem { get; private set; }

    /// <summary>The recording PC turned the sign-in down (its password changed): the connect window is needed.</summary>
    public bool SignInNeeded { get; private set; }

    /// <summary>The Connection button: change the recording PC or its password.</summary>
    public event Action? ConnectionRequested;

    /// <summary>Reachable or not, signed in or not.</summary>
    public event Action? ConnectionChanged;

    /// <summary>Someone is playing a recording, so it's not a good moment to update the app.</summary>
    public bool PlayingRecording { get; set; }

    public void Start()
    {
        _timer.Start();
        Poll();
    }

    public void Dispose()
    {
        _timer.Stop();
        _stop.Cancel();
        _client.Dispose();
    }

    // ------------------------------------------------------------------ keeping up to date

    private void Poll()
    {
        if (_polling)
        {
            _pollAgain = true;
            return;
        }
        _ = PollAsync();
    }

    private async Task PollAsync()
    {
        _polling = true;
        try
        {
            do
            {
                _pollAgain = false;
                await PollOnceAsync();
            }
            while (_pollAgain && !_stop.IsCancellationRequested);
        }
        finally
        {
            _polling = false;
        }
    }

    private async Task PollOnceAsync()
    {
        var since = DateTime.Now - _statusAt;
        var every = Problem != null || SignInNeeded ? StatusEveryWhileUnreachable : StatusEvery;
        if (since < every && !_listWanted && _toCheck.Count == 0) return;
        if (SignInNeeded && since < TimeSpan.FromMinutes(1)) return; // wait for the connect window

        var ct = _stop.Token;
        try
        {
            var status = await _client.GetAsync<WebStatus>("api/status", ct);
            var arrived = DateTime.Now;
            var offset = arrived - WebTime.FromMs(status.Now);
            if (Math.Abs(offset.TotalSeconds) < 2) offset = TimeSpan.Zero;
            if (Math.Abs((offset - _offset).TotalSeconds) >= 2 || (offset == TimeSpan.Zero) != (_offset == TimeSpan.Zero))
                _offset = TimeSpan.FromSeconds(Math.Round(offset.TotalSeconds));

            var before = _status;
            bool wasDown = Problem != null || SignInNeeded;
            _status = status;
            _statusAt = arrived;
            Problem = null;
            SignInNeeded = false;

            if (_mediaKey == null || arrived - _mediaKeyAt > NewMediaKeyAfter)
            {
                var key = await _client.GetAsync<MediaKeyAnswer>("api/media-key", ct);
                _mediaKey = key.Key;
                _mediaKeyAt = arrived;
            }

            if (_toCheck.Count > 0) await SendChecksAsync(ct);

            bool changed = status.Changes != _changes;
            bool sessionChanged = false;
            if (changed || _sessionAt == DateTime.MinValue || (status.Recording.Active && arrived - _sessionAt >= SessionEveryWhileRecording)
                || before?.Recording.File != status.Recording.File || before?.Recording.Active != status.Recording.Active)
                sessionChanged = await LoadSessionAsync(ct);
            if (changed || _listWanted || arrived - _listAt >= ListEvery)
                await LoadListAsync(ct);
            _changes = status.Changes;

            bool stateChanged = wasDown || before == null || sessionChanged ||
                                before.Recording.Active != status.Recording.Active ||
                                before.Recording.Stopping != status.Recording.Stopping ||
                                before.Camera.Configured != status.Camera.Configured;
            if (wasDown || before == null) ConnectionChanged?.Invoke();
            if (stateChanged) StreamStateChanged?.Invoke();
        }
        catch (SignInNeededException)
        {
            // Not signed in (yet, or any more): sign in with the password, at most once a minute.
            if (_password.Length > 0 && DateTime.Now - _signInTriedAt >= TimeSpan.FromMinutes(1))
            {
                _signInTriedAt = DateTime.Now;
                var (result, message) = await _client.SignInAsync(_password, ct);
                if (result == SignInResult.Ok)
                {
                    _statusAt = DateTime.MinValue;
                    _pollAgain = true;
                    return;
                }
                if (ct.IsCancellationRequested) return;
                GoneDown(signIn: result != SignInResult.Unreachable,
                    result == SignInResult.Refused ? $"Couldn't sign in to {Address}: {message}" : message ?? $"Couldn't sign in to {Address}.");
                return;
            }
            GoneDown(signIn: true, $"{Address} asked to sign in again (its password may have changed).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or NotSupportedException)
        {
            if (ct.IsCancellationRequested) return;
            GoneDown(signIn: false, $"Can't reach {Address}. {RecorderClient.Describe(ex)}");
        }
    }

    private void GoneDown(bool signIn, string problem)
    {
        bool news = Problem != problem || SignInNeeded != signIn;
        _statusAt = DateTime.Now;
        if (!news) return;
        Problem = problem;
        SignInNeeded = signIn;
        Log(problem);
        ConnectionChanged?.Invoke();
        StreamStateChanged?.Invoke();
    }

    private bool Reachable => _status != null && Problem == null && !SignInNeeded;

    /// <summary>The current recording's files. True when they changed (a file started or ended).</summary>
    private async Task<bool> LoadSessionAsync(CancellationToken ct)
    {
        var answer = await _client.GetAsync<WebRecordings>("api/recordings?session=1", ct);
        var before = Signature(_session); // (before Apply changes the shared objects)
        var files = answer.Files.Select(Apply).ToList();
        bool changed = before != Signature(files);
        _session = files;
        _sessionAt = DateTime.Now;
        MergeStates(answer.Files);
        return changed;
    }

    private static string Signature(List<RecordingFile> files) =>
        string.Join("|", files.Select(f => f.Path + (f.IsActive ? "*" : "")));

    private async Task LoadListAsync(CancellationToken ct)
    {
        _listWanted = false;
        long to = WebTime.Ms(DateTime.Now - _offset + TimeSpan.FromDays(2));
        var answer = await _client.GetAsync<WebRecordings>($"api/recordings?from=0&to={to}", ct);
        _listAt = DateTime.Now;

        var newest = answer.Files.OrderByDescending(f => f.Start).Take(MostFilesListed).Select(Apply).ToList();
        _all = answer.Files.Select(f => (f.Name, ToLocal(f.Start), ToLocal(f.End), f.Size)).ToList();
        MergeStates(answer.Files);
        Sync(_files, newest);

        // Forget recordings that are gone (deleted on the recording PC, e.g. by tidying up old ones).
        var present = new HashSet<string>(answer.Files.Select(f => f.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var name in _known.Keys.Where(n => !present.Contains(n)).ToList())
            if (!_session.Any(s => string.Equals(s.Path, name, StringComparison.OrdinalIgnoreCase))) _known.Remove(name);
    }

    /// <summary>Makes the list show <paramref name="wanted"/> without rebuilding it (keeps what's selected).</summary>
    private static void Sync(ObservableCollection<RecordingFile> list, List<RecordingFile> wanted)
    {
        var keep = new HashSet<RecordingFile>(wanted);
        for (int i = list.Count - 1; i >= 0; i--)
            if (!keep.Contains(list[i])) list.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < list.Count && ReferenceEquals(list[i], wanted[i])) continue;
            int at = list.IndexOf(wanted[i]);
            if (at >= 0) list.Move(at, i);
            else list.Insert(i, wanted[i]);
        }
    }

    private DateTime ToLocal(long ms) => WebTime.FromMs(ms) + _offset;

    /// <summary>The (shared) RecordingFile for a recording, brought up to date.</summary>
    private RecordingFile Apply(WebFile f)
    {
        var start = ToLocal(f.Start);
        if (!_known.TryGetValue(f.Name, out var file) || file.Started != start)
        {
            file = new RecordingFile(f.Name, start);
            _known[f.Name] = file;
        }
        file.IsActive = f.Active;
        file.Size = f.Size;
        file.Ended = f.Active ? null : ToLocal(f.End);
        file.DetectionSummary = f.Check == "working" ? "checking…" : f.Summary;
        return file;
    }

    private void MergeStates(List<WebFile> files)
    {
        var states = new Dictionary<string, FileState>(_states, StringComparer.OrdinalIgnoreCase);
        var changed = new List<string>();
        foreach (var f in files)
        {
            IReadOnlyList<DetectedEvent>? events = f.Check == "none" ? null : f.Events.Select(ToEvent).ToList();
            var state = new FileState(f.Check, events, ToLocal(f.Start), ToLocal(f.End), f.Size, f.Active, f.Summary);
            if (!states.TryGetValue(f.Name, out var old) || old.Check != state.Check || old.Summary != state.Summary ||
                (old.Events?.Count ?? -1) != (events?.Count ?? -1))
                changed.Add(f.Name);
            states[f.Name] = state;
        }
        _states = states;
        foreach (var name in changed) DetectionsChanged?.Invoke(name);
    }

    private static DetectedEvent ToEvent(WebEvent e) => new()
    {
        Category = e.C switch { "person" => DetectionCategory.Person, "vehicle" => DetectionCategory.Vehicle, _ => DetectionCategory.Animal },
        Start = e.S,
        End = e.E,
        Count = Math.Max(1, e.N),
        Score = 1,
        BestAt = e.T,
        Box = e.B is { Length: 4 } b ? new NormBox((float)b[0], (float)b[1], (float)b[2], (float)b[3]) : default,
    };

    private FileState? StateOf(string name) => _states.TryGetValue(name, out var s) ? s : null;

    // ------------------------------------------------------------------ IViewerHost: live

    public LibVLC LibVlc => _libVlc;
    public AppSettings Settings => _settings;
    public bool IsRemote => true;
    public string ViewerTitle => $"Ready RTSP Viewer — {Address}";

    public bool IsConnected => Reachable && _status!.Camera.Configured && _mediaKey != null;

    public string? LiveLocation => IsConnected ? _client.MediaUrl("api/live.mp4", null, _mediaKey!) : null;

    public RtspTransport Transport => RtspTransport.Auto;

    public string NotConnectedText(bool haveRecordings)
    {
        if (SignInNeeded) return $"{Problem} Click Connection to enter the password.";
        if (Problem != null) return Problem + " Trying again…";
        if (_status == null) return $"Connecting to {Address}…";
        if (!_status.Camera.Configured) return $"No camera is set up on {Address} yet.";
        return "Connecting…";
    }

    public void ToggleConnection() => ConnectionRequested?.Invoke();

    // (the viewer app's settings are its Connection window, which Connect opens)
    bool IViewerHost.HasSettings => false;
    void IViewerHost.OpenSettings() { }

    // ------------------------------------------------------------------ IViewerHost: moving the camera

    public PtzInfo? CameraMoves => IsConnected ? _status!.Camera.Move : null;

    public Task<string?> MoveCameraAsync(CameraMove move, string hold) =>
        AskCameraAsync("api/camera/move", new { pan = move.Pan, tilt = move.Tilt, zoom = move.Zoom, hold });

    public Task<string?> StopCameraAsync(string hold) => AskCameraAsync("api/camera/stop", new { hold });

    public Task<string?> CameraGoToAsync(string? preset) => AskCameraAsync("api/camera/goto", new { preset });

    private async Task<string?> AskCameraAsync(string path, object body)
    {
        try
        {
            return await _client.PostAsync(path, body, _stop.Token);
        }
        catch (SignInNeededException)
        {
            return $"{Address} asked to sign in again.";
        }
    }

    // ------------------------------------------------------------------ IViewerHost: recording

    public bool IsRecording => Reachable && _status!.Recording.Active;
    public bool IsStoppingRecording => Reachable && _status!.Recording.Stopping;

    public async void ToggleRecording()
    {
        if (!Reachable)
        {
            StatusMessage?.Invoke(NotConnectedText(false));
            return;
        }
        bool start = !_status!.Recording.Active;
        StatusMessage?.Invoke(start ? $"Starting the recording on {Address}…" : $"Stopping the recording on {Address}…");
        try
        {
            var error = await _client.PostAsync(start ? "api/recording/start" : "api/recording/stop", new { }, _stop.Token);
            if (error != null) StatusMessage?.Invoke(error);
        }
        catch (SignInNeededException)
        {
            GoneDown(signIn: true, $"{Address} asked to sign in again.");
        }
        _statusAt = DateTime.MinValue;
        Poll();
    }

    public (TimeSpan Remaining, double Progress)? NextFileCountdown()
    {
        if (!IsRecording || _status!.Recording.NextFileIn is not double next) return null;
        double left = Math.Max(0, next - (DateTime.Now - _statusAt).TotalSeconds);
        double progress = _status.Recording.NextFileProgress ?? 0;
        double total = next / Math.Max(0.0001, 1 - progress);
        return (TimeSpan.FromSeconds(left), total > 0 ? Math.Clamp(1 - left / total, 0, 1) : progress);
    }

    public IReadOnlyList<RecordingFile> CurrentRecordingFiles => _session;

    // ------------------------------------------------------------------ IViewerHost: recordings

    public ObservableCollection<RecordingFile> FolderFiles => _files;

    public string RecordingsFolder => _status is { } s && s.Disk.Folder.Length > 0 ? $"{Address}  ·  {s.Disk.Folder}" : Address;

    public void RefreshFolderFiles()
    {
        _listWanted = true;
        Poll();
    }

    public IReadOnlyList<(string Path, DateTime Start, DateTime End, long Size)> ListRecordings() => _all;

    public DateTime? LastWrite(RecordingFile file) => StateOf(file.Path)?.End;

    public bool Exists(RecordingFile file) => StateOf(file.Path) != null;

    public (string Location, FromType Type) MediaFor(RecordingFile file) =>
        (_client.MediaUrl("api/download", "file=" + Uri.EscapeDataString(file.Path) + "&inline=1", _mediaKey ?? ""), FromType.FromLocation);

    public string FfmpegInput(RecordingFile file) => MediaFor(file).Location;

    public string? FfmpegPath => FfmpegLocator.Find(null);

    public string FfmpegHint => "on this PC (to add it, run: winget install Gyan.FFmpeg)";

    public DateTime ClockStart(RecordingFile file) => file.Started;

    public TimeSpan? ActivityRange { get; set; }

    // ------------------------------------------------------------------ IViewerHost: people and vehicles

    public IDetectionView Detections => this;

    // The recording PC only sends what its Detection card is set to show.
    public bool Shows(DetectionCategory category) => true;

    public void ScanForDetections(RecordingFile file)
    {
        // Gathered up and sent together (the viewer asks for a whole period one file at a time).
        _toCheck.Add(file.Path);
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Poll));
    }

    private async Task SendChecksAsync(CancellationToken ct)
    {
        var names = _toCheck.ToList();
        _toCheck.Clear();
        var answer = await _client.PostForJsonAsync("api/detection/check", new { files = names }, ct);
        if (answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("message", out var message) &&
            message.GetString() is { Length: > 0 } text)
            StatusMessage?.Invoke(text);
        _listWanted = true;
    }

    public IReadOnlyList<DetectedEvent>? EventsFor(string videoPath) => StateOf(videoPath)?.Events;
    public bool IsLoaded(string videoPath) => true; // what was found comes with the list
    public bool IsWorkingOn(string videoPath) => StateOf(videoPath)?.Check == "working";
    public bool IsOutdated(string videoPath) => StateOf(videoPath)?.Check == "outdated";

    // ------------------------------------------------------------------ IViewerHost: the rest

    public string SnapshotFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Ready RTSP Viewer");

    public async Task<byte[]?> PictureAsync(RecordingFile file, DetectedEvent found, CancellationToken ct)
    {
        if (!Reachable) return null;
        var query = "file=" + Uri.EscapeDataString(file.Path) + "&t=" + FfmpegRun.Num(Thumbnails.TimeOf(found));
        if (Thumbnails.BoxOf(found) is { } b)
            query += "&b=" + string.Join(",", new double[] { b.X, b.Y, b.W, b.H }.Select(FfmpegRun.Num));
        try
        {
            return await _client.GetBytesAsync("api/picture?" + query, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or SignInNeededException)
        {
            return null;
        }
    }

    /// <summary>Clips from the recording PC are saved on this PC, in Videos.</summary>
    public string ClipFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Ready RTSP Viewer");

    public async Task<(string? Path, string? Error)> SaveClipAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        // Times on this PC's clock; the recording PC's clock may be a little off.
        long fromMs = WebTime.Ms(from - _offset), toMs = WebTime.Ms(to - _offset);
        try
        {
            Directory.CreateDirectory(ClipFolder);
            var path = ClipMaker.FreePath(ClipFolder, ClipMaker.FileName(FilePrefix, from));
            var error = await _client.DownloadAsync($"api/clip?from={fromMs}&to={toMs}", path, ct);
            if (error != null) return (null, error);
            Log($"Saved a clip from {Address}: {path}");
            return (path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    public string FilePrefix => "camera";
    public KeyGesture? ViewerGesture => null;
    public KeyGesture? FullscreenViewerGesture => null;
    public void OnFullscreenViewerShortcut() { }
    public void Log(string message) => AppLog.Write(message);

    public event Action? StreamStateChanged;
    public event Action<string>? DetectionsChanged;
    public event Action<string>? StatusMessage;
}
