namespace RtspRecorder.Services.Onvif;

/// <summary>
/// Moves the camera while a button is held. Whoever holds it says so again and again (<see cref="MoveAsync"/>, at least
/// once a second); when that ends, by letting go or because the app, the page or the network went away, the camera is
/// stopped. Commands go out one at a time and in order, so a stop never overtakes the move before it, and a quick tap
/// still moves it a little. A stop that doesn't get through is tried again.
/// Each press has a name of its own (its "hold"): word of a press that was already let go, arriving late over the
/// network, doesn't set the camera moving again, and when two people move it at once the newest press counts.
/// </summary>
internal sealed class CameraMover : IDisposable
{
    /// <param name="Renew">While held, the camera is told again this often.</param>
    /// <param name="LetGo">Not told anything for this long: it's as if the button was let go.</param>
    /// <param name="Tap">The least a tap moves for.</param>
    /// <param name="Again">Between tries of a stop that didn't get through.</param>
    /// <param name="Late">A press this long after it was let go again (the two overtook each other) still counts as a tap.</param>
    internal sealed record Timing(TimeSpan Renew, TimeSpan LetGo, TimeSpan Tap, TimeSpan Again, TimeSpan Late);

    internal static readonly Timing Usual = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2),
        TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(1));

    /// <summary>What the camera is told to stop by itself after, should this PC be cut off from it.</summary>
    public static readonly TimeSpan CameraStopsAfter = TimeSpan.FromSeconds(3);

    private const int StopTries = 4;

    private readonly Func<CameraMove, CancellationToken, Task> _move;
    private readonly Func<CancellationToken, Task> _stop;
    private readonly Timing _t;
    private readonly CancellationTokenSource _end = new();
    private readonly SemaphoreSlim _news = new(0, 1);
    private readonly object _lock = new();
    private readonly Task _work;

    private CameraMove _wanted;
    private CameraMove? _pressed;      // a move asked for that hasn't been sent yet (a tap is over before that)
    private long _until;               // when the button counts as let go
    private TaskCompletionSource<string?>? _handled;
    private string? _hold;                            // whose press it is
    private readonly Queue<string> _over = new();     // presses let go, or that a newer one took over from
    private readonly Dictionary<string, long> _unheard = []; // let go (when) before word of the press itself came

    public CameraMover(Func<CameraMove, CancellationToken, Task> move, Func<CancellationToken, Task> stop, Timing? timing = null)
    {
        _move = move;
        _stop = stop;
        _t = timing ?? Usual;
        _work = Task.Run(WorkAsync);
    }

    /// <summary>The camera is being moved now.</summary>
    public bool Moving { get; private set; }

    /// <summary>The button is held (say so at least once a second). Returns what went wrong, or null.</summary>
    public Task<string?> MoveAsync(CameraMove move, string? hold = null)
    {
        if (move.IsStill) return StopAsync(hold);
        lock (_lock)
        {
            if (hold != null && _over.Contains(hold))
            {
                // A quick tap over the network: letting go overtook the press. It still moves it a little.
                if (!_unheard.Remove(hold, out long at) || Environment.TickCount64 - at > _t.Late.TotalMilliseconds || !_wanted.IsStill) return Nothing;
                _pressed = move;
                return News();
            }
            if (hold != _hold)
            {
                Over(_hold);
                _hold = hold;
            }
            if (move != _wanted) _pressed = move;
            _wanted = move;
            _until = Environment.TickCount64 + (long)_t.LetGo.TotalMilliseconds;
            return News();
        }
    }

    /// <summary>The button was let go (null: whoever's it is, stop).</summary>
    public Task<string?> StopAsync(string? hold = null)
    {
        lock (_lock)
        {
            if (hold != null && hold != _hold && !_over.Contains(hold))
            {
                if (_unheard.Count >= 20) _unheard.Clear();
                _unheard[hold] = Environment.TickCount64;
            }
            Over(hold ?? _hold);
            if (hold != null && _hold != null && hold != _hold) return Nothing; // someone else is moving it now
            _hold = null;
            _wanted = default;
            return News();
        }
    }

    private static readonly Task<string?> Nothing = Task.FromResult<string?>(null);

    private void Over(string? hold)
    {
        if (hold == null || _over.Contains(hold)) return;
        _over.Enqueue(hold);
        while (_over.Count > 200) _over.Dequeue();
    }

    private Task<string?> News()
    {
        if (_end.IsCancellationRequested) return Nothing;
        _handled ??= new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_news.CurrentCount == 0) _news.Release();
        return _handled.Task;
    }

    private async Task WorkAsync()
    {
        var sent = default(CameraMove);
        bool mayMove = false; // told to move since it was last stopped
        long sentAt = 0;
        while (true)
        {
            CameraMove wanted;
            CameraMove? pressed;
            TaskCompletionSource<string?>? handled;
            long now = Environment.TickCount64;
            lock (_lock)
            {
                if (now >= _until) _wanted = default;
                (wanted, pressed, handled) = (_wanted, _pressed, _handled);
                (_pressed, _handled) = (null, null);
            }
            string? problem = null;
            var send = pressed ?? (!wanted.IsStill && (wanted != sent || now - sentAt >= _t.Renew.TotalMilliseconds) ? wanted : null);
            if (send is { } move && !_end.IsCancellationRequested)
            {
                (mayMove, sent, sentAt, Moving) = (true, move, now, true);
                problem = await TryAsync(ct => _move(move, ct)).ConfigureAwait(false);
            }
            if (wanted.IsStill && mayMove)
            {
                await WaitAsync(_t.Tap - TimeSpan.FromMilliseconds(Environment.TickCount64 - sentAt)).ConfigureAwait(false);
                string? stopProblem = null;
                for (int i = 0; i < StopTries; i++)
                {
                    if (i > 0) await Task.Delay(_t.Again).ConfigureAwait(false);
                    // (also as the app closes: a stop isn't cut short)
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    stopProblem = await TryAsync(_ => _stop(limit.Token)).ConfigureAwait(false);
                    if (stopProblem == null) break;
                }
                problem ??= stopProblem;
                (mayMove, sent, Moving) = (false, default, false);
            }
            handled?.TrySetResult(problem);

            if (_end.IsCancellationRequested && !mayMove) return;
            TimeSpan wait;
            lock (_lock)
            {
                now = Environment.TickCount64;
                wait = _wanted.IsStill && !mayMove
                    ? Timeout.InfiniteTimeSpan
                    : TimeSpan.FromMilliseconds(Math.Clamp(Math.Min(_until - now, sentAt + (long)_t.Renew.TotalMilliseconds - now), 0, 5000));
            }
            try
            {
                await _news.WaitAsync(wait, _end.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                lock (_lock) _wanted = default; // closing: stop it first
            }
        }
    }

    private static async Task WaitAsync(TimeSpan time)
    {
        if (time > TimeSpan.Zero) await Task.Delay(time).ConfigureAwait(false);
    }

    private async Task<string?> TryAsync(Func<CancellationToken, Task> action)
    {
        try
        {
            await action(_end.Token).ConfigureAwait(false);
            return null;
        }
        catch (OnvifException ex)
        {
            return ex.Message;
        }
        catch (OperationCanceledException)
        {
            return "The camera didn't answer in time.";
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException or IOException)
        {
            return "The camera couldn't be reached.";
        }
    }

    /// <summary>Stops the camera if it's moving, and ends. The task is done once it has been told.</summary>
    public Task EndAsync()
    {
        _end.Cancel();
        return _work;
    }

    public void Dispose() => _ = EndAsync();
}
