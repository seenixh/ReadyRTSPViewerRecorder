namespace RtspRecorder.Services.Detection;

/// <summary>
/// Finds people and vehicles in recordings: live, by following the file being recorded as it grows, and for older
/// recordings, by checking them one at a time in the background. Results are saved next to each recording
/// (<see cref="DetectionStore"/>). Everything runs on this PC.
/// Events are raised on background threads.
/// </summary>
public sealed class DetectionService : IDisposable, IDetectionView
{
    /// <summary>How often a file that's being recorded is read again for what's new.</summary>
    private static readonly TimeSpan ChunkDelay = TimeSpan.FromSeconds(3);

    private readonly Func<string?> _findFfmpeg;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly Dictionary<string, Work> _working = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DetectionFile?> _saved = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _queue = [];
    private CancellationTokenSource _scanCts = new();
    private Task? _scanTask;
    private Task<ObjectDetector?>? _detector;
    private bool _useGraphicsCard = true;
    private DetectionOptions _options = new();
    private string _scanStatus = "";
    private bool _disposed;

    public DetectionService(Func<string?> findFfmpeg, Action<string> log)
    {
        _findFfmpeg = findFfmpeg;
        _log = log;
    }

    /// <summary>The results for this recording changed (new or longer events, or checked for the first time).</summary>
    public event Action<string>? Changed;

    /// <summary><see cref="Status"/> or <see cref="ScanStatus"/> changed.</summary>
    public event Action? StatusChanged;

    /// <summary>
    /// Something new was found in the recording being made (a person, vehicle or animal starting to move, outside the
    /// areas to ignore): what alerts are sent for. Not raised when checking recordings afterwards.
    /// </summary>
    public event Action<string, DetectedEvent>? Found;

    /// <summary>
    /// A recording has been checked as far as it goes: <c>Complete</c> when the whole of it was (not stopped part way),
    /// <c>Live</c> when it was followed while being recorded.
    /// </summary>
    public event Action<DetectionFinished>? Finished;

    /// <summary>What to look for. Applies to recordings checked from now on.</summary>
    public DetectionOptions Options
    {
        get { lock (_lock) return _options; }
        set { lock (_lock) _options = value; }
    }

    /// <summary>Use the graphics card when it can (otherwise the CPU, which is slower, so it looks less closely).</summary>
    public bool UseGraphicsCard
    {
        get => _useGraphicsCard;
        set
        {
            lock (_lock)
            {
                if (_useGraphicsCard == value) return;
                _useGraphicsCard = value;
                // Reloaded on next use (anything running keeps the one it has).
                _detector = null;
            }
        }
    }

    /// <summary>"the graphics card" / "the CPU" once the model has loaded; null before.</summary>
    public string? Device { get; private set; }

    /// <summary>What the live part is doing, for the Detection card.</summary>
    public string Status { get; private set; } = "";

    /// <summary>What the background check of older recordings is doing.</summary>
    public string ScanStatus
    {
        get => _scanStatus;
        private set
        {
            _scanStatus = value;
            StatusChanged?.Invoke();
        }
    }

    public bool IsScanning
    {
        get { lock (_lock) return _scanTask is { IsCompleted: false }; }
    }

    // ------------------------------------------------------------------ results

    /// <summary>What was found in a recording so far; null if it hasn't been checked (and isn't being checked).</summary>
    public IReadOnlyList<DetectedEvent>? EventsFor(string videoPath)
    {
        Work? work;
        DetectionOptions options;
        lock (_lock)
        {
            _working.TryGetValue(videoPath, out work);
            options = _options;
        }
        if (work != null)
        {
            lock (work)
            {
                return work.Tracker?.Events.Where(e => !options.IsIgnored(e.Box)).Select(e => e with { }).ToList()
                       ?? (IReadOnlyList<DetectedEvent>)[];
            }
        }

        DetectionFile? file;
        lock (_lock)
        {
            if (!_saved.TryGetValue(videoPath, out file))
            {
                file = DetectionStore.Load(videoPath);
                _saved[videoPath] = file;
            }
        }
        // Areas to ignore also hide what was found there before they were chosen (it's kept: removing the area
        // brings it back).
        if (file == null || options.Ignore.Count == 0) return file?.Events;
        return file.Events.Where(e => !options.IsIgnored(e.Box)).ToList();
    }

    /// <summary>The results for this recording are in memory already (<see cref="EventsFor"/> won't read the disk).</summary>
    public bool IsLoaded(string videoPath)
    {
        lock (_lock) return _working.ContainsKey(videoPath) || _saved.ContainsKey(videoPath);
    }

    /// <summary>True while the recording is being checked (live or in the background).</summary>
    public bool IsWorkingOn(string videoPath)
    {
        lock (_lock) return _working.ContainsKey(videoPath) || _queue.Contains(videoPath, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Fully checked (results saved for the whole recording) by the current version of the detector.</summary>
    public bool IsChecked(string videoPath)
    {
        EventsFor(videoPath);
        lock (_lock) return _saved.TryGetValue(videoPath, out var f) && f is { Complete: true, Outdated: false };
    }

    /// <summary>The saved results come from an older version of the detector (worth checking again).</summary>
    public bool IsOutdated(string videoPath)
    {
        EventsFor(videoPath);
        lock (_lock) return !_working.ContainsKey(videoPath) && _saved.TryGetValue(videoPath, out var f) && f is { Outdated: true };
    }

    /// <summary>Forget cached results (e.g. after the recordings were deleted).</summary>
    public void Forget(string videoPath)
    {
        lock (_lock) _saved.Remove(videoPath);
    }

    // ------------------------------------------------------------------ live: the file being recorded

    /// <summary>
    /// Starts checking a recording as it's being written. <paramref name="stillRecording"/> says whether the
    /// recorder is still adding to it (if it pauses for a while, following picks up again where it left off).
    /// </summary>
    public void Follow(string videoPath, Func<bool> stillRecording)
    {
        Work work;
        lock (_lock)
        {
            if (_disposed || _working.ContainsKey(videoPath)) return;
            _queue.RemoveAll(q => string.Equals(q, videoPath, StringComparison.OrdinalIgnoreCase));
            work = new Work(videoPath, live: true);
            _working[videoPath] = work;
        }
        work.Task = Task.Run(() => RunAsync(work, stillRecording));
    }

    /// <summary>Stops following recordings being written (detection turned off).</summary>
    public void StopFollowing()
    {
        List<Work> live;
        lock (_lock) live = _working.Values.Where(w => w.Live).ToList();
        foreach (var w in live) w.Cts.Cancel();
    }

    // ------------------------------------------------------------------ older recordings

    /// <summary>Adds recordings to the background check (each once; ones being recorded are skipped).</summary>
    public void Scan(IEnumerable<string> videoPaths)
    {
        lock (_lock)
        {
            if (_disposed) return;
            foreach (var path in videoPaths)
            {
                if (_working.ContainsKey(path) || _queue.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
                _queue.Add(path);
            }
            if (_scanTask is { IsCompleted: false } || _queue.Count == 0) return;
            if (_scanCts.IsCancellationRequested) _scanCts = new CancellationTokenSource();
            var ct = _scanCts.Token;
            _scanTask = Task.Run(() => ScanLoopAsync(ct));
        }
    }

    public void CancelScans()
    {
        lock (_lock)
        {
            _queue.Clear();
            _scanCts.Cancel();
            foreach (var w in _working.Values.Where(w => !w.Live)) w.Cts.Cancel();
        }
    }

    private async Task ScanLoopAsync(CancellationToken ct)
    {
        int done = 0;
        while (!ct.IsCancellationRequested)
        {
            string path;
            int left;
            Work work;
            lock (_lock)
            {
                if (_queue.Count == 0) break;
                path = _queue[0];
                _queue.RemoveAt(0);
                left = _queue.Count;
                if (_working.ContainsKey(path)) continue;
                work = new Work(path, live: false);
                _working[path] = work;
            }
            using var link = ct.Register(() => work.Cts.Cancel());
            work.Progress = p => ScanStatus = $"Checking {Path.GetFileName(path)} ({done + 1} of {done + 1 + left}): {p:0} %";
            ScanStatus = $"Checking {Path.GetFileName(path)} ({done + 1} of {done + 1 + left})…";
            await RunAsync(work, () => false).ConfigureAwait(false);
            done++;
        }
        ScanStatus = ct.IsCancellationRequested ? "Stopped checking older recordings." : done > 0 ? $"Checked {done} recording(s)." : "";
    }

    // ------------------------------------------------------------------ the work itself

    private async Task RunAsync(Work work, Func<bool> stillRecording)
    {
        var ct = work.Cts.Token;
        string path = work.Path;
        bool complete = false;
        try
        {
            var detector = await LoadDetectorAsync().ConfigureAwait(false);
            var ffmpeg = _findFfmpeg();
            if (detector == null || ffmpeg == null) return;
            if (work.Live) SetStatus($"Looking for people and vehicles in the recording, on {detector.Device}.");

            // A file that has only just been started may not have its header written yet.
            (int Width, int Height, double Seconds)? info = null;
            for (int attempt = 0; attempt < 60 && info == null && !ct.IsCancellationRequested; attempt++)
            {
                info = await FrameReader.ProbeAsync(ffmpeg, path, ct).ConfigureAwait(false);
                if (info == null) await Task.Delay(500, ct).ConfigureAwait(false);
            }
            if (info is not { } video) return;

            // On the graphics card, each frame is looked at in two halves (finds smaller, more distant people);
            // the CPU is slower, so it looks at whole frames, fewer per second.
            bool halves = detector.UsesGraphicsCard;
            double fps = halves ? 3 : 2;
            var options = Options with { FramesPerSecond = fps };
            var tracker = new MovementTracker(options, (double)video.Width / video.Height);
            var meter = new MotionMeter(fps, options.CameraMoves);
            var (frameWidth, frameHeight) = ObjectDetector.FrameSize(video.Width, video.Height, halves);
            float minScore = new[] { options.PersonScore, options.VehicleScore, options.AnimalScore }.Min();
            // The part of the picture looked at again in full detail, with its own record of what changes there.
            var closeUp = FrameReader.CloseUp.For(options.CloseUp, video.Width, video.Height);
            var closeUpArea = closeUp?.AreaIn(video.Width, video.Height);
            var closeUpMeter = closeUp != null ? new MotionMeter(fps) : null;
            lock (work) work.Tracker = tracker;

            bool changed = false;
            tracker.EventChanged += _ => changed = true;
            var started = new List<DetectedEvent>();
            if (work.Live) tracker.EventStarted += e => started.Add(e);
            double next = 0, lastSave = 0;
            while (!ct.IsCancellationRequested)
            {
                // A file being recorded is read in chunks: everything written since the last chunk.
                bool recordingBefore = work.Live && stillRecording();
                int frames = 0;
                // Checking recordings afterwards (older ones, or ones picked in a list or on the web page) runs at low
                // priority so it never slows down recording, the viewer or other programs; following the recording
                // being made stays at normal priority so its marks keep up.
                await foreach (var frame in FrameReader.ReadAsync(ffmpeg, path, frameWidth, frameHeight, fps, next, closeUp, lowPriority: !work.Live, ct).ConfigureAwait(false))
                {
                    var found = DetectAt(detector, !work.Live, frame.Pixels, frame.Width, frame.Height, halves, minScore);
                    meter.Push(frame.Pixels, frame.Width, frame.Height);
                    found = found.Select(d => d with { Motion = meter.MotionIn(d.Box) }).ToList();
                    if (closeUp != null && frame.CloseUpPixels is { } near)
                    {
                        var close = DetectAt(detector, !work.Live, near, closeUp.OutWidth, closeUp.OutHeight, halves: false, minScore);
                        closeUpMeter!.Push(near, closeUp.OutWidth, closeUp.OutHeight);
                        close = close.Select(d => d with { Motion = closeUpMeter.MotionIn(d.Box) }).ToList();
                        found = ObjectDetector.WithCloseUp(found, close, closeUpArea!.Value);
                    }
                    // Nothing that stands in an area to ignore (a busy street) is followed or marked.
                    if (options.Ignore.Count > 0) found = found.Where(d => !options.IsIgnored(d.Box)).ToList();
                    lock (work) tracker.Add(frame.Seconds, found, meter.CameraMoving);
                    if (started.Count > 0)
                    {
                        var news = started.Select(e => e with { }).ToList();
                        started.Clear();
                        foreach (var e in news) Found?.Invoke(path, e);
                    }
                    next = frame.Seconds + 1 / fps;
                    frames++;

                    if (changed)
                    {
                        changed = false;
                        Changed?.Invoke(path);
                    }
                    if (!work.Live && video.Seconds > 0) work.Progress?.Invoke(Math.Min(100, frame.Seconds * 100 / video.Seconds));
                }

                // Checked to the end: a finished file is done; one still being recorded is read again shortly.
                // (Once recording of it has stopped, one more chunk picks up its last few seconds.)
                if (!work.Live || !recordingBefore) break;
                if (next - lastSave >= 30)
                {
                    lastSave = next;
                    Save(work, complete: false);
                }
                await Task.Delay(frames > 0 ? ChunkDelay : ChunkDelay * 2, ct).ConfigureAwait(false);
            }
            complete = !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
            // Stopped (detection turned off, or the app is closing).
        }
        catch (Exception ex)
        {
            _log($"Detection: {Path.GetFileName(path)}: {ex.Message}");
        }
        finally
        {
            Save(work, complete);
            lock (_lock) _working.Remove(path);
            if (work.Live)
            {
                bool anyLive;
                lock (_lock) anyLive = _working.Values.Any(w => w.Live);
                if (!anyLive) SetStatus("");
            }
            Changed?.Invoke(path);
            bool saved;
            lock (work) saved = work.Tracker != null;
            if (saved) Finished?.Invoke(new DetectionFinished(path, work.Live, complete));
        }
    }

    private void Save(Work work, bool complete)
    {
        List<DetectedEvent> events;
        lock (work)
        {
            if (work.Tracker == null) return; // never got going (no picture yet)
            events = work.Tracker.Events.Select(e => e with { }).ToList();
        }
        var data = new DetectionFile { Complete = complete, Events = events };
        DetectionStore.Save(work.Path, data);
        lock (_lock) _saved[work.Path] = data;
    }

    /// <summary>Runs the model on this thread, below normal priority for <paramref name="lowPriority"/> work.</summary>
    private static List<Detection> DetectAt(ObjectDetector detector, bool lowPriority, byte[] pixels, int width, int height,
        bool halves, float minScore)
    {
        if (!lowPriority) return detector.Detect(pixels, width, height, halves, minScore);
        // A thread-pool thread: lowered for this call only, and put back before it goes back to the pool.
        var thread = Thread.CurrentThread;
        var before = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        try { return detector.Detect(pixels, width, height, halves, minScore); }
        finally { thread.Priority = before; }
    }

    private Task<ObjectDetector?> LoadDetectorAsync()
    {
        lock (_lock)
        {
            if (_detector != null) return _detector;
            bool gpu = _useGraphicsCard;
            _detector = Task.Run(() =>
            {
                try
                {
                    var model = ObjectDetector.DefaultModelPath;
                    if (!File.Exists(model))
                    {
                        _log("Detection: the model file is missing: " + model);
                        SetStatus("The detection model is missing. Reinstall Ready RTSP Viewer/Recorder.");
                        return null;
                    }
                    var detector = new ObjectDetector(model, gpu);
                    Device = detector.Device;
                    _log($"Detection: model loaded, running on {detector.Device}.");
                    return detector;
                }
                catch (Exception ex)
                {
                    _log("Detection: couldn't load the model: " + ex.Message);
                    SetStatus("Couldn't start detection: " + ex.Message);
                    return (ObjectDetector?)null;
                }
            });
            return _detector;
        }
    }

    private void SetStatus(string status)
    {
        Status = status;
        StatusChanged?.Invoke();
    }

    public void Dispose()
    {
        List<Work> all;
        lock (_lock)
        {
            _disposed = true;
            _queue.Clear();
            _scanCts.Cancel();
            all = _working.Values.ToList();
        }
        foreach (var w in all) w.Cts.Cancel();
        try { Task.WaitAll(all.Select(w => w.Task ?? Task.CompletedTask).ToArray(), TimeSpan.FromSeconds(5)); }
        catch { /* closing anyway */ }
    }

    private sealed class Work(string path, bool live)
    {
        public string Path { get; } = path;
        public bool Live { get; } = live;
        public CancellationTokenSource Cts { get; } = new();
        public MovementTracker? Tracker { get; set; }
        public Task? Task { get; set; }
        public Action<double>? Progress { get; set; }
    }
}

/// <summary>A recording has been checked as far as it goes (see <see cref="DetectionService.Finished"/>).</summary>
public sealed record DetectionFinished(string Path, bool Live, bool Complete);
