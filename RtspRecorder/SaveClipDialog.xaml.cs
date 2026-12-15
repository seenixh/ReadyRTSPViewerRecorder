using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RtspRecorder.Services;
using RtspRecorder.Services.Detection;
using Brush = System.Windows.Media.Brush;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RtspRecorder;

/// <summary>A recording around a clip: when it starts, and how far it can be played (and saved).</summary>
internal readonly record struct ClipFile(RecordingFile File, DateTime Start, DateTime End);

/// <summary>
/// Saves part of the recordings as a clip. Shows the recording from 3 minutes before the clip to 3 minutes after,
/// with pictures along a strip and the clip between two yellow ends to drag (or times to type), plays it to see
/// whether it's right, and remembers the extra time chosen for the next clips if asked to.
/// </summary>
public partial class SaveClipDialog : Window
{
    private static readonly TimeSpan Around = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan EndPreview = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Jump = TimeSpan.FromSeconds(10);
    private const int FindExtraSeconds = 5;    // a find's clip starts with this much before and after, unless remembered
    private const int MostExtraSeconds = 180;
    private static readonly string[] TimeFormats = [@"h\:mm\:ss", @"hh\:mm\:ss", @"h\:mm", @"hh\:mm"];

    private readonly IViewerHost _host;
    private readonly Func<DateTime, DateTime, List<ClipFile>> _filesBetween;
    private readonly Func<IReadOnlyList<ClipFile>, List<(DetectionCategory Category, DateTime Start, DateTime End)>> _findsIn;
    private readonly TimelineMark? _find;
    private readonly DateTime _baseFrom, _baseTo; // what was found or marked: the extra time is counted from it
    private readonly int _volume;
    private readonly bool _ready;

    // What's shown: around the clip as it started (further, when a time further out is typed)
    private DateTime _wantedStart, _wantedEnd;
    private DateTime _shownStart, _shownEnd;       // the strip and the slider
    private DateTime _recordedStart, _recordedEnd; // how far the clip's ends can go
    private List<ClipFile> _files = [];
    private List<(DateTime Start, DateTime End)> _parts = [];

    private DateTime _from, _to;
    private bool _endSelected;

    // The player (LibVLC is called off the UI thread, one call after another)
    private VlcMediaPlayer? _player;
    private readonly object _queueLock = new();
    private Task _queue = Task.CompletedTask;
    private int _generation, _startedGeneration;
    private ClipFile? _playing;
    private DateTime _target;
    private long _expectedMs;
    private DateTime _issuedAt;
    private DateTime _lastPosition;
    private bool _atEnd;
    private DateTime? _stopAt;   // playing the clip (or one of its ends): pause there
    private DateTime _playFrom;

    private readonly DispatcherTimer _timer, _previewWait, _seekWait;
    private int _tick;
    private bool _sliderDragging, _settingSlider;
    private DateTime _seekTo;
    private string? _dragNote;
    private Window? _overlay;

    // Pictures along the strip
    private CancellationTokenSource _pictures = new();
    private readonly SemaphoreSlim _pictureGate = new(3);
    private (double From, double To, ImageSource? Picture)[] _cells = [];
    private readonly HashSet<int> _cellsAsked = [];

    // Saving
    private CancellationTokenSource? _saving;
    private (DateTime From, DateTime To)? _savedTimes;
    private string? _message;
    private bool _messageIsError;
    private bool _closed;

    /// <summary>Something was recorded around the clip (else there's nothing to show, and the window isn't shown).</summary>
    public bool HasRecording { get; }

    /// <summary>Where the clip was saved (the last one, if it was saved more than once).</summary>
    public string? SavedPath { get; private set; }

    internal SaveClipDialog(IViewerHost host, DateTime from, DateTime to, TimelineMark? find,
        Func<DateTime, DateTime, List<ClipFile>> filesBetween,
        Func<IReadOnlyList<ClipFile>, List<(DetectionCategory Category, DateTime Start, DateTime End)>> findsIn,
        int volume, bool muted)
    {
        InitializeComponent();
        _host = host;
        _filesBetween = filesBetween;
        _findsIn = findsIn;
        _find = find;
        _volume = volume;
        if (to < from) (from, to) = (to, from);
        from = WholeSecond(from, up: false);
        to = WholeSecond(to, up: true);
        _baseFrom = from;
        _baseTo = to;

        var settings = host.Settings;
        var (start, end, _, _) = StartingClip(settings, from, to, find != null);
        _wantedStart = start - Around;
        _wantedEnd = end + Around;
        HasRecording = Measure(rescale: true);
        if (HasRecording)
        {
            _from = Between(start, _recordedStart, _recordedEnd - OneSecond);
            _to = Between(end, _from + OneSecond, _recordedEnd);
        }

        var day = from.Date == DateTime.Today ? "" : from.ToString("ddd d MMM ");
        HeaderText.Text = find != null
            ? TimelineMarks.Summary(find).TrimEnd('.')
            : $"The part you marked, {day}{from:HH:mm:ss}–{to:HH:mm:ss}";
        // (a clip marked with C: back to what was marked)
        if (find == null) ResetText.Text = "Reset to what you marked";
        IntroText.Text = "From 3 minutes before the clip to 3 minutes after. Drag the yellow ends to add time to the clip " +
                         "or take it away, and watch it until it's right.";
        SaveButton.ToolTip = "Save the clip as an MP4 in " + (host.IsRemote
            ? "Videos › Ready RTSP Viewer on this PC"
            : "the Clips folder inside the recordings folder") + ". The video is copied as it was recorded, so it " +
            "starts at the camera's keyframe just before the start (usually a second or two before). Enter saves it too.";
        RememberBox.IsChecked = settings.ClipRememberExtra;
        RememberBox.ToolTip = "The next clips start with this much before and after what was found or marked. " +
                              "It's kept each time you save a clip while this is ticked.";
        MuteToggle.IsChecked = muted;
        UpdateMuteUi();

        // Fits the screen
        var area = SystemParameters.WorkArea;
        Width = Math.Min(Width, area.Width - 40);
        Height = Math.Min(Height, area.Height - 40);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => OnTick();
        // An end moved and then held still (dragging, or with the arrow keys): it's played.
        _previewWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _previewWait.Tick += (_, _) =>
        {
            _previewWait.Stop();
            PlayEnd(_endSelected);
        };
        // Dragging along the strip or the slider: the picture follows a moment later.
        _seekWait = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _seekWait.Tick += (_, _) =>
        {
            _seekWait.Stop();
            Watch(_seekTo);
        };

        Strip.HandlePressed += end =>
        {
            if (TimeBoxHasKeyboard) ReturnKeyboard(); // (a time being typed is taken first)
            _endSelected = end;
            UpdateClipUi();
        };
        Strip.HandleMoved += (end, share) =>
        {
            SetEnd(end, TimeAt(share));
            _dragNote = end ? $"The clip ends at {_to:HH:mm:ss}" : $"The clip starts at {_from:HH:mm:ss}";
            _previewWait.Stop();
            _previewWait.Start();
            UpdatePlayUi();
        };
        Strip.HandleReleased += end =>
        {
            _dragNote = null;
            _previewWait.Stop();
            PlayEnd(end);
        };
        Strip.Scrubbed += (share, done) =>
        {
            _seekTo = TimeAt(share);
            _seekWait.Stop();
            if (done) Watch(_seekTo);
            else _seekWait.Start();
            UpdatePlayUi();
        };
        Strip.SizeChanged += (_, _) => LineUpStrip();
        PositionSlider.SizeChanged += (_, _) => LineUpStrip();
        PositionSlider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _sliderDragging = true));
        PositionSlider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
        {
            _sliderDragging = false;
            _seekWait.Stop();
            Watch(_shownStart + TimeSpan.FromSeconds(PositionSlider.Value));
        }));
        PositionSlider.ValueChanged += (_, _) =>
        {
            if (_settingSlider) return;
            _seekTo = _shownStart + TimeSpan.FromSeconds(PositionSlider.Value);
            _seekWait.Stop();
            if (_sliderDragging) _seekWait.Start();
            else Watch(_seekTo);
            UpdatePlayUi();
        };
        FromBox.LostKeyboardFocus += (_, _) => TypedTime(end: false);
        ToBox.LostKeyboardFocus += (_, _) => TypedTime(end: true);

        if (HasRecording) UpdateClipUi(); // (else it isn't shown)
        _ready = true;
        Loaded += OnLoaded;
    }

    /// <summary>
    /// The clip of <paramref name="from"/>..<paramref name="to"/> (a find, or what was marked) as it starts: with the
    /// extra time remembered, or else 5 seconds around a find. Quick save saves just this. In whole seconds.
    /// </summary>
    internal static (DateTime From, DateTime To, int Before, int After) StartingClip(AppSettings settings, DateTime from,
        DateTime to, bool find)
    {
        if (to < from) (from, to) = (to, from);
        from = WholeSecond(from, up: false);
        to = WholeSecond(to, up: true);
        int before = settings.ClipRememberExtra ? settings.ClipExtraBeforeSeconds : find ? FindExtraSeconds : 0;
        int after = settings.ClipRememberExtra ? settings.ClipExtraAfterSeconds : find ? FindExtraSeconds : 0;
        var start = from - TimeSpan.FromSeconds(before);
        var end = to + TimeSpan.FromSeconds(after);
        if (end - start > ClipMaker.Longest) end = start + ClipMaker.Longest;
        if (end - start < OneSecond) end = start + OneSecond;
        return (start, end, before, after);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _player = new VlcMediaPlayer(_host.LibVlc)
        {
            // The keyboard and mouse stay with this window, so the shortcuts work while the video has the mouse.
            EnableKeyInput = false,
            EnableMouseInput = false,
        };
        _player.Playing += (_, _) => Dispatcher.InvokeAsync(OnPlaying);
        VideoView.MediaPlayer = _player;
        Keyboard.Focus(KeySink);
        _timer.Start();
        PlayClip();
        // Once the strip has its size
        Dispatcher.BeginInvoke(() =>
        {
            LineUpStrip();
            LoadPictures(fresh: true);
        }, DispatcherPriority.Loaded);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _saving?.Cancel(); // (a clip being saved is stopped, and nothing is left behind)
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _timer.Stop();
        _previewWait.Stop();
        _seekWait.Stop();
        _pictures.Cancel();
        if (_player is { } player)
        {
            _generation++;
            var stop = Enqueue(() => player.Stop());
            if (stop.Wait(TimeSpan.FromSeconds(3)))
            {
                VideoView.MediaPlayer = null;
                player.Dispose();
            }
        }
        base.OnClosed(e);
    }

    // ------------------------------------------------------------------ what's shown

    /// <summary>
    /// Looks at what's recorded around the clip: the recordings and the parts of the time they cover. With
    /// <paramref name="rescale"/>, the strip shows that time anew (else only what's recorded is brought up to date: a
    /// recording still being made keeps growing into the strip). False if nothing was recorded.
    /// </summary>
    private bool Measure(bool rescale)
    {
        var files = _filesBetween(_wantedStart, _wantedEnd);
        files.Sort((a, b) => a.Start.CompareTo(b.Start));
        var parts = new List<(DateTime Start, DateTime End)>();
        foreach (var f in files)
        {
            var a = Max(f.Start, _wantedStart);
            var b = Min(f.End, _wantedEnd);
            if (b - a < OneSecond) continue;
            if (parts.Count > 0 && a <= parts[^1].End + OneSecond) parts[^1] = (parts[^1].Start, Max(parts[^1].End, b));
            else parts.Add((a, b));
        }
        if (parts.Count == 0) return false;

        _files = files;
        _parts = parts;
        _recordedStart = parts[0].Start;
        _recordedEnd = parts[^1].End;
        if (rescale)
        {
            // A recording that's still being made shows the rest of the 3 minutes too, to be filled as it records.
            bool growing = files.Any(f => f.File.IsActive) && _recordedEnd < _wantedEnd;
            _shownStart = _recordedStart;
            _shownEnd = growing ? _wantedEnd : _recordedEnd;
            _settingSlider = true;
            PositionSlider.Maximum = Math.Max(1, (_shownEnd - _shownStart).TotalSeconds);
            _settingSlider = false;
            ShownStartText.Text = _shownStart.ToString("HH:mm:ss");
            ShownEndText.Text = _shownEnd.ToString("HH:mm:ss");
        }
        else
        {
            _recordedStart = Max(_recordedStart, _shownStart);
            _recordedEnd = Min(_recordedEnd, _shownEnd);
        }

        // Where nothing was recorded, and what was found
        var missing = new List<(double From, double To)>();
        var at = _shownStart;
        foreach (var (a, b) in parts)
        {
            if (a - at >= OneSecond) missing.Add((Share(at), Share(a)));
            at = Max(at, b);
        }
        if (_shownEnd - at >= OneSecond) missing.Add((Share(at), 1));
        Strip.Missing = missing;
        var finds = new List<(double From, double To, Brush Brush)>();
        foreach (var (category, start, end) in _findsIn(files))
        {
            if (end > _shownStart && start < _shownEnd) finds.Add((Share(start), Share(end), TimelineMarks.BrushFor(category)));
        }
        Strip.Finds = finds;
        Strip.InvalidateVisual();
        return true;
    }

    /// <summary>Every couple of seconds: a recording still being made grows; one deleted meanwhile goes.</summary>
    private void Remeasure()
    {
        if (!Measure(rescale: false))
        {
            _message = "The recording around the clip is no longer there.";
            _messageIsError = true;
            UpdateClipUi();
            return;
        }
        var from = Between(_from, _recordedStart, _recordedEnd - OneSecond);
        var to = Between(_to, from + OneSecond, _recordedEnd);
        if (from != _from || to != _to)
        {
            _from = from;
            _to = to;
            UpdateClipUi();
        }
        LoadPictures(fresh: false);
    }

    private double Share(DateTime t) =>
        Math.Clamp((t - _shownStart).TotalSeconds / Math.Max(1, (_shownEnd - _shownStart).TotalSeconds), 0, 1);

    private DateTime TimeAt(double share) =>
        _shownStart + TimeSpan.FromSeconds(Math.Clamp(share, 0, 1) * (_shownEnd - _shownStart).TotalSeconds);

    /// <summary>The recording that has <paramref name="t"/>, if one does.</summary>
    private ClipFile? FileAt(DateTime t)
    {
        foreach (var f in _files)
            if (f.Start <= t && t < f.End) return f;
        return null;
    }

    /// <summary>The strip's pictures and marks line up with the slider's track under it.</summary>
    private void LineUpStrip()
    {
        if (PositionSlider.Template?.FindName("PART_Track", PositionSlider) is Track track && track.ActualWidth > 0)
        {
            double thumb = track.Thumb?.ActualWidth ?? 0;
            var origin = track.TranslatePoint(new Point(0, 0), Strip);
            Strip.TrackLeft = origin.X + thumb / 2;
            Strip.TrackWidth = Math.Max(1, track.ActualWidth - thumb);
        }
        else
        {
            Strip.TrackLeft = ClipStrip.HandleWidth;
            Strip.TrackWidth = Math.Max(1, Strip.ActualWidth - 2 * ClipStrip.HandleWidth);
        }
    }

    /// <summary>
    /// Pictures along the strip, made with FFmpeg: those around the clip first. <paramref name="fresh"/> starts again
    /// (the strip shows another stretch of time); otherwise only those not asked for yet (a recording being made has
    /// reached them).
    /// </summary>
    private void LoadPictures(bool fresh)
    {
        if (fresh)
        {
            _pictures.Cancel();
            _pictures = new CancellationTokenSource();
            double height = Math.Max(1, Strip.ActualHeight - 8);
            int count = Math.Clamp((int)Math.Round(Strip.TrackWidth / (height * 16 / 9)), 4, 24);
            _cells = new (double From, double To, ImageSource? Picture)[count];
            for (int i = 0; i < count; i++) _cells[i] = ((double)i / count, (double)(i + 1) / count, null);
            _cellsAsked.Clear();
            Strip.Pictures = _cells;
            Strip.InvalidateVisual();
        }
        if (_host.FfmpegPath is not { } ffmpeg || _cells.Length == 0) return;

        int pixels = (int)Math.Round((Strip.ActualHeight - 8) * VisualTreeHelper.GetDpi(this).DpiScaleY / 2) * 2;
        double middle = Share(_from + (_to - _from) / 2);
        var cells = _cells;
        var ct = _pictures.Token;
        foreach (int i in Enumerable.Range(0, cells.Length).OrderBy(i => Math.Abs((i + 0.5) / cells.Length - middle)))
        {
            if (_cellsAsked.Contains(i)) continue;
            // From the middle of the longest recorded stretch in its part of the strip (part of it may be a gap)
            var (a, b) = (TimeAt((double)i / cells.Length), TimeAt((double)(i + 1) / cells.Length));
            DateTime? at = null;
            var longest = OneSecond;
            foreach (var (start, end) in _parts)
            {
                var from = Max(start, a);
                var to = Min(Min(end, b), _recordedEnd - OneSecond);
                if (to - from < longest) continue;
                longest = to - from;
                at = from + (to - from) / 2;
            }
            if (at is not { } t || FileAt(t) is not { } file) continue;
            _cellsAsked.Add(i);
            _ = LoadPictureAsync(ffmpeg, file, t, Math.Max(32, pixels), cells, i, ct);
        }
    }

    private async Task LoadPictureAsync(string ffmpeg, ClipFile file, DateTime t, int height,
        (double From, double To, ImageSource? Picture)[] cells, int i, CancellationToken ct)
    {
        bool entered = false;
        try
        {
            await _pictureGate.WaitAsync(ct);
            entered = true;
            var picture = await FrameGrabber.PictureAsync(ffmpeg, _host.FfmpegInput(file.File), (t - file.Start).TotalSeconds, height, ct);
            if (picture == null || ct.IsCancellationRequested || _closed) return;
            cells[i] = (cells[i].From, cells[i].To, picture);
            Strip.InvalidateVisual();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _host.Log("Save a clip: no picture for the strip: " + ex.Message);
        }
        finally
        {
            if (entered) _pictureGate.Release();
        }
    }

    // ------------------------------------------------------------------ playing

    private Task Enqueue(Action action)
    {
        lock (_queueLock)
        {
            _queue = _queue.ContinueWith(_ =>
            {
                try { action(); }
                catch (Exception ex) { Dispatcher.InvokeAsync(() => _host.Log("Save a clip: " + ex.Message)); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return _queue;
        }
    }

    /// <summary>Plays from <paramref name="t"/> (a gap between recordings skips to the next one).</summary>
    private void Seek(DateTime t)
    {
        if (_player == null) return;
        t = Between(t, _recordedStart, _recordedEnd - TimeSpan.FromSeconds(0.5));
        foreach (var f in _files)
        {
            if (f.End <= t || f.End - f.Start < OneSecond) continue;
            PlayAt(f, Max(t, f.Start));
            return;
        }
    }

    private void PlayAt(ClipFile file, DateTime t)
    {
        if (_player is not { } player) return;
        var offset = t - file.Start;
        // A file still being written is opened again: the player only knows the length it had when it was opened.
        bool sameFile = _playing is { } p && string.Equals(p.File.Path, file.File.Path, StringComparison.OrdinalIgnoreCase)
                        && !file.File.IsActive && _startedGeneration == _generation
                        && player.State is VLCState.Playing or VLCState.Paused;
        _playing = file;
        _target = t;
        _lastPosition = t;
        _expectedMs = (long)offset.TotalMilliseconds;
        _issuedAt = DateTime.Now;
        _atEnd = false;

        if (sameFile)
        {
            long ms = _expectedMs;
            Enqueue(() =>
            {
                // Resumed first: a seek while paused shows a half-made picture until the next keyframe.
                if (player.State == VLCState.Paused) player.SetPause(false);
                player.Time = ms;
            });
        }
        else
        {
            ShowPlaceholder("Loading the recording…");
            var (location, type) = _host.MediaFor(file.File);
            double seconds = offset.TotalSeconds;
            var libVlc = _host.LibVlc;
            int generation = ++_generation;
            Enqueue(() =>
            {
                if (generation != Volatile.Read(ref _generation)) return;
                using (var media = new Media(libVlc, location, type))
                {
                    if (seconds > 0.05) media.AddOption(":start-time=" + seconds.ToString("0.###", CultureInfo.InvariantCulture));
                    player.Play(media);
                }
                Dispatcher.InvokeAsync(() =>
                {
                    if (generation == _generation) _startedGeneration = generation;
                });
            });
        }
        UpdatePlayUi();
    }

    private void OnPlaying()
    {
        if (_closed) return;
        PlaceholderText.Visibility = Visibility.Collapsed;
        ApplyAudio();
        UpdatePlayUi();
    }

    private void ShowPlaceholder(string text)
    {
        PlaceholderText.Text = text;
        PlaceholderText.Visibility = Visibility.Visible;
    }

    /// <summary>The moment on screen (the one asked for, until the player has got there).</summary>
    private DateTime Position()
    {
        if (_player == null || _playing is not { } file || _startedGeneration != _generation) return _target;
        long time = _player.Time;
        var since = DateTime.Now - _issuedAt;
        bool settled = time >= 0 && ((time >= _expectedMs - 1500 && time <= _expectedMs + since.TotalMilliseconds + 1500)
                                     || since > TimeSpan.FromSeconds(3));
        return settled ? file.Start + TimeSpan.FromMilliseconds(time) : _target;
    }

    private bool IsPlaying => _player?.State == VLCState.Playing && !_atEnd;

    private void OnTick()
    {
        if (_player == null || _closed) return;
        if (++_tick % 10 == 0) Remeasure();

        var state = _player.State;
        if (_playing is { } file && _startedGeneration == _generation && !_atEnd)
        {
            if (state == VLCState.Ended)
            {
                OnFileEnded(file);
            }
            else if (state == VLCState.Error)
            {
                _atEnd = true;
                ShowPlaceholder($"Couldn't play {file.File.FileName}.");
                _host.Log($"Save a clip: couldn't play {file.File.Path}");
            }
            else if (state == VLCState.Playing)
            {
                var position = Position();
                _lastPosition = position;
                if (_stopAt is { } stop && DateTime.Now - _issuedAt > TimeSpan.FromSeconds(1.2))
                {
                    // Watching somewhere else since: it plays on.
                    if (position < _playFrom - TimeSpan.FromSeconds(2) || position > stop + TimeSpan.FromSeconds(3)) _stopAt = null;
                    else if (position >= stop) Pause();
                }
                // The end of what's shown (or recorded so far)
                if (position >= _shownEnd - TimeSpan.FromSeconds(0.3) || position >= _recordedEnd - TimeSpan.FromSeconds(0.3)) Pause();
            }
        }
        UpdatePlayUi();
    }

    /// <summary>The end of a recording: on with the next one, or more of the one still being written.</summary>
    private void OnFileEnded(ClipFile file)
    {
        var position = Max(_lastPosition, file.Start);
        var next = _files.FirstOrDefault(f => f.Start >= file.End - OneSecond && f.End - f.Start >= OneSecond
                                              && !string.Equals(f.File.Path, file.File.Path, StringComparison.OrdinalIgnoreCase));
        if (next.File != null && next.Start < _shownEnd)
        {
            PlayAt(next, next.Start);
            return;
        }
        var now = _files.FirstOrDefault(f => string.Equals(f.File.Path, file.File.Path, StringComparison.OrdinalIgnoreCase));
        if (now.File is { IsActive: true } && position < _recordedEnd - OneSecond)
        {
            PlayAt(now, position);
            return;
        }
        _atEnd = true;
        _stopAt = null;
        UpdatePlayUi();
    }

    private void Pause()
    {
        _stopAt = null;
        if (_player is { } player) Enqueue(() => player.SetPause(true));
    }

    private void TogglePlay()
    {
        if (_player is not { } player) return;
        if (IsPlaying)
        {
            Pause();
            return;
        }
        var position = Position();
        if (_atEnd || player.State is not VLCState.Paused
            || position >= _recordedEnd - OneSecond || position >= _shownEnd - OneSecond)
        {
            // From the end, or nothing playing: the clip again.
            PlayClip();
            return;
        }
        Enqueue(() => player.SetPause(false));
    }

    /// <summary>Plays from <paramref name="t"/> on (picked on the strip or the slider, or a jump).</summary>
    private void Watch(DateTime t)
    {
        _stopAt = null;
        Seek(t);
    }

    /// <summary>Plays the clip from start to end, then pauses.</summary>
    private void PlayClip()
    {
        _playFrom = _from;
        _stopAt = _to;
        Seek(_from);
    }

    /// <summary>Plays the first few seconds of the clip, or the last few, then pauses: what an end looks like.</summary>
    private void PlayEnd(bool end)
    {
        if (end)
        {
            _playFrom = Max(_from, _to - EndPreview);
            _stopAt = _to;
        }
        else
        {
            _playFrom = _from;
            _stopAt = Min(_to, _from + EndPreview);
        }
        Seek(_playFrom);
    }

    private void ApplyAudio()
    {
        if (_player is not { } player) return;
        int volume = _volume;
        bool muted = MuteToggle.IsChecked == true;
        Enqueue(() =>
        {
            player.Volume = volume; // above 100 amplifies, as in VLC
            player.Mute = muted;
        });
    }

    private void UpdateMuteUi()
    {
        bool muted = MuteToggle.IsChecked == true;
        MuteIcon.Text = muted ? "" : "";
        MuteToggle.ToolTip = muted ? "Unmute (M)" : "Mute (M)";
    }

    private void UpdatePlayUi()
    {
        if (_closed) return;
        // While dragging along the strip or the slider, where it's being dragged to
        var position = Strip.IsScrubbing || _sliderDragging ? _seekTo : Position();
        Strip.Playhead = Share(position);
        if (!_sliderDragging)
        {
            _settingSlider = true;
            PositionSlider.Value = Math.Clamp((position - _shownStart).TotalSeconds, 0, PositionSlider.Maximum);
            _settingSlider = false;
        }
        PositionText.Text = _dragNote != null ? _dragNote + "  ·  let go to watch it" : $"{position:HH:mm:ss}  ·  {Where(position)}";
        PlayPauseIcon.Text = IsPlaying ? "" : "";
        PlayPauseButton.ToolTip = IsPlaying ? "Pause (Space)" : "Play (Space)";
    }

    /// <summary>"in the clip", "12 s before the clip" …</summary>
    private string Where(DateTime t)
    {
        if (_from - t >= OneSecond) return Amount(_from - t) + " before the clip";
        if (t - _to >= OneSecond) return Amount(t - _to) + " after the clip";
        if (_to - t < OneSecond) return "the end of the clip";
        return t - _from < OneSecond ? "the start of the clip" : "in the clip";
    }

    // ------------------------------------------------------------------ the clip

    /// <summary>Moves one end of the clip to (about) <paramref name="t"/>, as far as it can go.</summary>
    private void SetEnd(bool end, DateTime t)
    {
        t = WholeSecond(t + TimeSpan.FromSeconds(0.5), up: false);
        if (end) _to = Between(t, _from + OneSecond, Min(_recordedEnd, _from + ClipMaker.Longest));
        else _from = Between(t, Max(_recordedStart, _to - ClipMaker.Longest), _to - OneSecond);
        _endSelected = end;
        _message = null;
        UpdateClipUi();
    }

    /// <summary>The clip as it would be with no extra time: just what was found (or marked), as far as it's recorded.</summary>
    private (DateTime From, DateTime To) Bare()
    {
        var from = Between(_baseFrom, _recordedStart, _recordedEnd - OneSecond);
        var to = Between(_baseTo, from + OneSecond, Min(_recordedEnd, from + ClipMaker.Longest));
        return (from, to);
    }

    /// <summary>Reset to activity only: the yellow ends go back round what was found (or marked), and it plays.</summary>
    private void Reset()
    {
        var bare = Bare();
        if ((_from, _to) == bare) return;
        (_from, _to) = bare;
        _message = null;
        UpdateClipUi();
        PlayClip();
    }

    /// <summary>The arrow keys: the chosen end a second (or 10) earlier or later.</summary>
    private void Nudge(int seconds)
    {
        var was = _endSelected ? _to : _from;
        SetEnd(_endSelected, was + TimeSpan.FromSeconds(seconds));
        if ((_endSelected ? _to : _from) == was)
        {
            ShowMessage(WhyNot(_endSelected, later: seconds > 0), error: true);
            return;
        }
        _previewWait.Stop();
        _previewWait.Start();
    }

    /// <summary>Why an end couldn't go further.</summary>
    private string WhyNot(bool end, bool later)
    {
        if (end && !later) return "The end has to be after the start.";
        if (!end && later) return "The start has to be before the end.";
        if (_to - _from >= ClipMaker.Longest - OneSecond) return $"A clip can be up to {ClipMaker.Longest.TotalMinutes:0} minutes long.";
        if (!later)
        {
            return _recordedStart > _wantedStart + OneSecond
                ? $"Nothing was recorded before {_recordedStart:HH:mm:ss}."
                : $"To start before {_recordedStart:HH:mm:ss}, type the time.";
        }
        if (_recordedEnd > DateTime.Now - TimeSpan.FromSeconds(15)) return "Nothing more is recorded yet.";
        return _recordedEnd < _wantedEnd - OneSecond
            ? $"Nothing was recorded after {_recordedEnd:HH:mm:ss}."
            : $"To end after {_recordedEnd:HH:mm:ss}, type the time.";
    }

    private bool TimeBoxHasKeyboard => FromBox.IsKeyboardFocusWithin || ToBox.IsKeyboardFocusWithin;

    /// <summary>The keyboard goes back to the window's shortcuts (a time being typed is taken).</summary>
    private void ReturnKeyboard() => Keyboard.Focus(KeySink);

    /// <summary>A time typed into one of the boxes (taken when the box loses the keyboard).</summary>
    private void TypedTime(bool end)
    {
        if (_closed) return;
        var box = end ? ToBox : FromBox;
        var was = end ? _to : _from;
        if (!TimeSpan.TryParseExact(box.Text.Trim(), TimeFormats, CultureInfo.InvariantCulture, out var time) || time >= TimeSpan.FromDays(1))
        {
            if (box.Text.Trim() != was.ToString("HH:mm:ss")) ShowMessage("Type the time as hours:minutes:seconds, for example 14:05:30.", error: true);
            UpdateClipUi();
            return;
        }
        // The nearest such time (a clip around midnight)
        var t = was.Date + time;
        if (t - was > TimeSpan.FromHours(12)) t -= TimeSpan.FromDays(1);
        else if (was - t > TimeSpan.FromHours(12)) t += TimeSpan.FromDays(1);
        if (t == WholeSecond(was, up: false))
        {
            UpdateClipUi();
            return;
        }

        if (t < _wantedStart || t > _wantedEnd)
        {
            // Further out than shown: the strip shows more (as far as a clip can be long).
            var other = end ? _from : _to;
            t = Between(t, other - ClipMaker.Longest, other + ClipMaker.Longest);
            _wantedStart = Min(_wantedStart, t - TimeSpan.FromSeconds(30));
            _wantedEnd = Max(_wantedEnd, t + TimeSpan.FromSeconds(30));
            if (Measure(rescale: true)) LoadPictures(fresh: true);
        }
        SetEnd(end, t);
        var got = end ? _to : _from;
        if (got != t) ShowMessage(WhyNot(end, later: t > got), error: true);
        PlayEnd(end);
    }

    private void ShowMessage(string text, bool error)
    {
        _message = text;
        _messageIsError = error;
        UpdateClipUi();
    }

    /// <summary>How much more (or less) the clip has than what was found or marked, before and after it.</summary>
    private (TimeSpan Before, TimeSpan After) Extra() => (_baseFrom - _from, _to - _baseTo);

    private void UpdateClipUi()
    {
        if (_closed) return;
        Strip.ClipSpan = (Share(_from), Share(_to));
        Strip.EndSelected = _endSelected;
        if (!FromBox.IsKeyboardFocusWithin) FromBox.Text = _from.ToString("HH:mm:ss");
        if (!ToBox.IsKeyboardFocusWithin) ToBox.Text = _to.ToString("HH:mm:ss");
        DayText.Text = _from.Date == DateTime.Today ? "" : _from.ToString("ddd d MMM");

        var (before, after) = Extra();
        string what = _find != null ? "what was found" : "what you marked";
        LengthText.Text = "Length " + Format.Duration(_to - _from);
        ExtraText.Text = Clamp(before) == TimeSpan.Zero && Clamp(after) == TimeSpan.Zero && before >= TimeSpan.Zero && after >= TimeSpan.Zero
            ? "Just " + what
            : $"{Signed(before)} before and {Signed(after)} after {what}";
        RememberText.Text = $"Start the next clips with this extra time ({Amount(Clamp(before))} before, " +
                            $"{Amount(Clamp(after))} after)";
        bool bare = (_from, _to) == Bare();
        ResetButton.IsEnabled = !bare;
        ResetButton.ToolTip = bare
            ? (_find != null ? "The clip is just what was found." : "The clip is just what you marked.")
            : (_find != null ? "Move the yellow ends back to just what was found, and watch it (R)"
                : "Move the yellow ends back to just what you marked, and watch it (R)");

        bool saving = _saving != null;
        bool savedAsIs = _savedTimes == (_from, _to);
        SaveButton.IsEnabled = !saving && !savedAsIs;
        SaveText.Text = savedAsIs ? "Saved" : SavedPath != null ? "Save again" : "Save clip";
        ShowButton.Visibility = SavedPath != null ? Visibility.Visible : Visibility.Collapsed;
        CancelText.Text = saving ? "Stop" : SavedPath != null ? "Done" : "Cancel";
        CancelButton.ToolTip = saving ? "Stop saving the clip (Esc)" : SavedPath != null ? "Close (Esc)" : "Close without saving (Esc)";
        Progress.Visibility = saving ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = saving ? "Saving the clip…" : _message ?? "";
        StatusText.SetResourceReference(TextBlock.ForegroundProperty,
            _messageIsError && !saving ? "SystemFillColorCriticalBrush" : "TextFillColorPrimaryBrush");
    }

    private static TimeSpan Clamp(TimeSpan extra) =>
        TimeSpan.FromSeconds(Math.Clamp(Math.Round(extra.TotalSeconds), 0, MostExtraSeconds));

    private static string Signed(TimeSpan t) => t < TimeSpan.Zero ? "−" + Amount(-t) : Amount(t);

    /// <summary>"5 s", "1 min 20 s", "3 min".</summary>
    internal static string Amount(TimeSpan t)
    {
        int seconds = (int)Math.Round(Math.Abs(t.TotalSeconds));
        if (seconds < 60) return $"{seconds} s";
        return seconds % 60 == 0 ? $"{seconds / 60} min" : $"{seconds / 60} min {seconds % 60} s";
    }

    private void Remember_Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        var settings = _host.Settings;
        settings.ClipRememberExtra = RememberBox.IsChecked == true;
        if (settings.ClipRememberExtra) KeepExtra();
        settings.Save();
    }

    /// <summary>The extra time of this clip, for the next ones.</summary>
    private void KeepExtra()
    {
        var (before, after) = Extra();
        _host.Settings.ClipExtraBeforeSeconds = (int)Clamp(before).TotalSeconds;
        _host.Settings.ClipExtraAfterSeconds = (int)Clamp(after).TotalSeconds;
    }

    // ------------------------------------------------------------------ saving

    private async void Save()
    {
        if (_saving != null || _closed) return;
        if (TimeBoxHasKeyboard) ReturnKeyboard(); // (takes a time being typed)
        if (_savedTimes == (_from, _to)) return;

        var (from, to) = (_from, _to);
        var cts = _saving = new CancellationTokenSource();
        _message = null;
        UpdateClipUi();
        (string? Path, string? Error) result;
        try
        {
            result = await _host.SaveClipAsync(from, to, cts.Token);
        }
        catch (Exception ex)
        {
            result = (null, ex.Message);
        }
        bool stopped = cts.IsCancellationRequested;
        _saving = null;
        cts.Dispose();
        if (_closed) return;

        if (result.Path is { } path && !stopped)
        {
            SavedPath = path;
            _savedTimes = (from, to);
            ShowMessage("Saved: " + System.IO.Path.GetFileName(path), error: false);
            if (RememberBox.IsChecked == true)
            {
                KeepExtra();
                _host.Settings.Save();
            }
        }
        else if (stopped)
        {
            ShowMessage("Stopped. The clip wasn't saved.", error: false);
        }
        else
        {
            ShowMessage("Couldn't save it. " + (result.Error ?? ""), error: true);
        }
    }

    private void Cancel()
    {
        if (_saving != null) _saving.Cancel();
        else Close();
    }

    // ------------------------------------------------------------------ buttons and keys

    private void Save_Click(object sender, RoutedEventArgs e) => Save();

    private void Cancel_Click(object sender, RoutedEventArgs e) => Cancel();

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void PlayClip_Click(object sender, RoutedEventArgs e) => PlayClip();

    private void Reset_Click(object sender, RoutedEventArgs e) => Reset();

    private void ToStart_Click(object sender, RoutedEventArgs e) => PlayEnd(end: false);

    private void ToEnd_Click(object sender, RoutedEventArgs e) => PlayEnd(end: true);

    private void Back_Click(object sender, RoutedEventArgs e) => Watch(Position() - Jump);

    private void Forward_Click(object sender, RoutedEventArgs e) => Watch(Position() + Jump);

    private void Video_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => TogglePlay();

    private void VideoOverlay_Loaded(object sender, RoutedEventArgs e)
    {
        // What's over the video is a window of its own. It's kept from taking the keyboard when clicked, so the
        // shortcuts keep going to this window, and any keys it does get are passed on.
        if (GetWindow((DependencyObject)sender) is not { } overlay || ReferenceEquals(overlay, this) || ReferenceEquals(overlay, _overlay)) return;
        _overlay = overlay;
        overlay.PreviewKeyDown += (_, args) => OnPreviewKeyDown(args);
        var handle = new WindowInteropHelper(overlay).Handle;
        if (handle != IntPtr.Zero)
        {
            const int GWL_EXSTYLE = -20;
            const long WS_EX_NOACTIVATE = 0x08000000;
            var style = GetWindowLongPtr(handle, GWL_EXSTYLE).ToInt64();
            SetWindowLongPtr(handle, GWL_EXSTYLE, new IntPtr(style | WS_EX_NOACTIVATE));
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        UpdateMuteUi();
        ApplyAudio();
    }

    private void Show_Click(object sender, RoutedEventArgs e)
    {
        if (SavedPath == null) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", SavedPath } });
        }
        catch (Exception ex)
        {
            ShowMessage("Couldn't open the folder: " + ex.Message, error: true);
        }
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        // A click anywhere else takes a time being typed.
        if (FromBox.IsKeyboardFocusWithin && !FromBox.IsMouseOver || ToBox.IsKeyboardFocusWithin && !ToBox.IsMouseOver)
            ReturnKeyboard();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TimeBoxHasKeyboard)
        {
            // Typing a time: Enter takes it, Esc puts it back.
            if (key == Key.Enter)
            {
                e.Handled = true;
                ReturnKeyboard();
            }
            else if (key == Key.Escape)
            {
                e.Handled = true;
                FromBox.Text = _from.ToString("HH:mm:ss");
                ToBox.Text = _to.ToString("HH:mm:ss");
                ReturnKeyboard();
            }
            base.OnPreviewKeyDown(e);
            return;
        }

        var mods = Keyboard.Modifiers;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            base.OnPreviewKeyDown(e);
            return;
        }
        bool shift = (mods & ModifierKeys.Shift) != 0;
        switch (key)
        {
            case Key.Space: TogglePlay(); break;
            case Key.Left: Nudge(shift ? -10 : -1); break;
            case Key.Right: Nudge(shift ? 10 : 1); break;
            case Key.Home: PlayEnd(end: false); break;
            case Key.End: PlayEnd(end: true); break;
            case Key.P: PlayClip(); break;
            case Key.R: Reset(); break;
            case Key.M:
                MuteToggle.IsChecked = MuteToggle.IsChecked != true;
                Mute_Click(this, new RoutedEventArgs());
                break;
            case Key.Enter: Save(); break;
            case Key.Escape: Cancel(); break;
            default:
                base.OnPreviewKeyDown(e);
                return;
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------ helpers

    private static DateTime Between(DateTime value, DateTime min, DateTime max) =>
        max < min ? min : value < min ? min : value > max ? max : value;

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    private static DateTime WholeSecond(DateTime t, bool up)
    {
        var down = new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, t.Kind);
        return up && down < t ? down.AddSeconds(1) : down;
    }
}
