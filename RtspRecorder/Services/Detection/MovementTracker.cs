namespace RtspRecorder.Services.Detection;

/// <summary>
/// Follows detected objects from frame to frame and turns the ones that really move into events. Things that stay
/// put (parked cars, a bush the model mistakes for a person) never become events; wind in the trees isn't
/// detected as anything in the first place. A person's event lasts while they're in view; a vehicle's only while
/// it's actually moving (from when it starts until it stops, not while it's parked).
/// </summary>
public sealed class MovementTracker
{
    /// <summary>A track that isn't seen for this long has left (people often pass behind something for a moment).</summary>
    private const double LostAfter = 4.0;
    /// <summary>Events of the same kind this close together are one event.</summary>
    private const double MergeGap = 4.0;
    /// <summary>Positions averaged at each end of a track when measuring how far it went (smooths box jitter).</summary>
    private const int Smoothing = 3;
    /// <summary>Share of a vehicle's box that must be changing (see <see cref="MotionMeter"/>) to count as moving.</summary>
    private const float VehicleMotion = 0.15f;
    /// <summary>A moving vehicle whose box hasn't shifted for this long has stopped (its event ends where it stopped).</summary>
    private const double StopAfter = 2.0;
    /// <summary>Seconds of sightings over which a moving vehicle's box must keep shifting.</summary>
    private const double MovingWindow = 2.0;
    /// <summary>How far (share of its size) / how much wider or narrower (log) a moving vehicle's box must get over that window.</summary>
    private const double KeepMoving = 0.08, KeepGrowing = 0.10;
    /// <summary>A vehicle that went out of sight while moving (behind the pillar) and one moving this soon after are one event.</summary>
    private const double HiddenGap = 10.0;
    /// <summary>Seconds before a vehicle's movement looked at to see whether it was standing still (parked) there.</summary>
    private const double HomeWindow = 10.0;
    /// <summary>A parked vehicle has left its spot once its box overlaps the spot's box less than this (intersection over union).</summary>
    private const float LeftHome = 0.5f;
    /// <summary>Seconds a parked vehicle that seems to start moving has to really leave its spot.</summary>
    private const double ConfirmWithin = 5.0;

    private readonly DetectionOptions _options;
    private readonly double _aspect;
    private readonly List<Track> _tracks = [];
    private readonly List<DetectedEvent> _events = [];
    /// <summary>Vehicle events whose vehicle went out of sight while still moving.</summary>
    private readonly HashSet<DetectedEvent> _vanished = new(ReferenceEqualityComparer.Instance);
    private int _nextId;
    private bool _cameraMoving;

    /// <param name="aspect">The picture's width divided by its height (boxes are shares of each, so distances need it).</param>
    public MovementTracker(DetectionOptions options, double aspect)
    {
        _options = options;
        _aspect = aspect > 0 ? aspect : 16.0 / 9;
    }

    /// <summary>Raised when an event starts or grows (live detection uses it to update the timeline).</summary>
    public event Action<DetectedEvent>? EventChanged;

    /// <summary>Raised when a new event starts (not when one joins an event already going on): what alerts are sent for.</summary>
    public event Action<DetectedEvent>? EventStarted;

    /// <summary>For tuning: describes each track when it starts (and, for vehicles, stops) moving.</summary>
    public Action<string>? Diagnostics { get; set; }

    /// <summary>All events so far, oldest first (the last ones may still be going on).</summary>
    public IReadOnlyList<DetectedEvent> Events => _events;

    /// <summary>Objects seen in the frame at <paramref name="time"/> (seconds, increasing).</summary>
    /// <param name="cameraMoving">The camera itself is turning or zooming, so everything shifts: what was already moving
    /// is still followed, but nothing new starts, and where things were before says nothing about them after.</param>
    public void Add(double time, IReadOnlyList<Detection> detections, bool cameraMoving = false)
    {
        if (cameraMoving) _tracks.RemoveAll(t => t.Event == null);
        _cameraMoving = cameraMoving;
        // A person in front of a parked car changes the picture under the car's box; that change isn't the car's.
        var people = detections.Where(d => d.Category == DetectionCategory.Person && d.Score >= 0.3f).Select(d => d.Box).ToList();
        foreach (var category in Enum.GetValues<DetectionCategory>())
        {
            if (!_options.Wants(category)) continue;
            float minScore = _options.MinScore(category);
            var found = detections.Where(d => d.Category == category && d.Score >= minScore).ToList();
            if (category == DetectionCategory.Vehicle && people.Count > 0)
                found = found.Select(d => people.Any(p => Overlap(p, d.Box) > 0.25f) ? d with { Motion = 0 } : d).ToList();
            Match(category, time, found);
        }

        foreach (var track in _tracks)
        {
            if (time - track.LastSeen <= LostAfter || track.Event == null) continue;
            // A vehicle that disappears while it's moving has usually only driven behind something (the pillar,
            // a bush) and is still going; a person who disappears in the middle of the picture (not by walking out
            // of it) has usually walked behind something. Either may continue the event when back in view.
            bool hidden = track.Category == DetectionCategory.Vehicle
                ? track.LastSeen - track.LastMoved <= StopAfter
                : !AtEdge(track.LastBox);
            if (hidden) _vanished.Add(track.Event);
        }
        _tracks.RemoveAll(t => time - t.LastSeen > LostAfter);
    }

    private void Match(DetectionCategory category, double time, List<Detection> found)
    {
        var tracks = _tracks.Where(t => t.Category == category).ToList();

        // Pair each detection with the track it most likely continues, best pairs first.
        var pairs = new List<(double Cost, Track Track, int Index)>();
        foreach (var track in tracks)
        {
            var last = track.LastBox;
            double gap = Math.Max(1, (time - track.LastSeen) * _options.FramesPerSecond); // frames since last seen
            for (int i = 0; i < found.Count; i++)
            {
                var box = found[i].Box;
                // Vehicles change size slowly. (Boxes around parked cars that flip between one car and two side by
                // side change a lot at once, and mustn't look like a car driving off.) People walking towards
                // the camera can grow quickly, more so after passing behind something.
                double sizeLimit = category == DetectionCategory.Vehicle
                    ? Math.Min(1.8, 1.4 + 0.05 * gap)
                    : Math.Min(3.0, 1.8 + 0.15 * gap);
                double widthRatio = box.W / last.W, heightRatio = box.H / last.H;
                // A moving vehicle going behind something (the pillar, a parked car) is hidden from the side: its box
                // gets narrower or wider while its height stays about the same. (Not a car that's been parked a
                // while: someone walking past it changes its box that way too.)
                bool justArrivedOrGoing = track.Hits < 20 || time - track.LastMoved <= StopAfter;
                double widthLimit = category == DetectionCategory.Vehicle && found[i].Motion >= VehicleMotion && justArrivedOrGoing
                                    && heightRatio <= 1.25 && heightRatio >= 1 / 1.25
                    ? 2.5 : sizeLimit;
                if (widthRatio > widthLimit || widthRatio < 1 / widthLimit || heightRatio > sizeLimit || heightRatio < 1 / sizeLimit)
                    continue;

                float iou = last.IntersectionOverUnion(box);
                double distance = Distance(box, last);
                double size = Math.Max(Math.Max(last.W * _aspect, last.H), Math.Max(box.W * _aspect, box.H));
                // Moving objects can travel about their own size between analysed frames, more over a gap.
                if (iou < 0.05 && distance > size * Math.Min(3.0, 0.9 + 0.4 * gap)) continue;
                pairs.Add(((1 - iou) + distance / size, track, i));
            }
        }

        var usedTracks = new HashSet<Track>();
        var usedDetections = new HashSet<int>();
        foreach (var (_, track, index) in pairs.OrderBy(p => p.Cost))
        {
            if (usedTracks.Contains(track) || usedDetections.Contains(index)) continue;
            usedTracks.Add(track);
            usedDetections.Add(index);
            Update(track, time, found[index]);
        }

        for (int i = 0; i < found.Count; i++)
        {
            if (_cameraMoving || usedDetections.Contains(i)) continue;
            var track = new Track(_nextId++, category);
            _tracks.Add(track);
            Update(track, time, found[i]);
        }
    }

    private void Update(Track track, double time, Detection detection)
    {
        track.Add(time, detection);
        if (track.Category == DetectionCategory.Vehicle)
        {
            UpdateVehicle(track, time, detection);
            return;
        }

        // People and animals: from when they first appeared for as long as they're in view, once they've moved.
        if (!track.Moving && track.Hits >= Smoothing + 1 && HasMoved(track))
        {
            track.Moving = true;
            Describe(track, "moving");
        }
        if (!track.Moving) return;
        track.Event ??= JoinOrStart(track.Category, track.FirstSeen, track);
        Extend(track.Event, time, detection);
    }

    /// <summary>
    /// Vehicles only count while they're actually moving: a car that drives in and parks is an event from when it
    /// started moving until it stopped, not for as long as it stays parked. A parked car that drives off again later
    /// is a new event.
    /// </summary>
    private void UpdateVehicle(Track track, double time, Detection detection)
    {
        var history = track.History;
        int runStart = RunStart(track);

        if (track.Home is { } home)
        {
            // A parked car that looked like it started moving: it only counts once it has really left its spot.
            // Something passing in front of it (a person carrying a board) makes its box shrink and grow back, but
            // the box ends up where it was.
            if (runStart < history.Count - 1 && detection.Box.IntersectionOverUnion(home) < LeftHome)
            {
                Describe(track, "left its spot");
                track.Home = null;
                track.Event = JoinOrStart(track.Category, track.PendingStart, track);
                track.LastMoved = time;
                Extend(track.Event, time, detection);
            }
            else if (time - track.PendingSince > ConfirmWithin)
            {
                Describe(track, "stayed in its spot");
                track.Home = null;
                track.RunsAfter = time;
            }
            return;
        }

        bool going = track.Event != null && time - track.LastMoved <= StopAfter;
        bool moving = going ? KeepsMoving(track, runStart) : StartsMoving(track, runStart);

        if (!moving)
        {
            if (track.Event != null && time - track.LastMoved > StopAfter)
            {
                // Stopped. Moving again later has to show up afresh, not ride on the movement that got it here.
                // If the picture under it kept changing, it's more likely still going but mostly out of sight
                // (behind the pillar), so it may continue the event when it comes back into view.
                var since = history.Where(h => h.Time > track.LastMoved).ToList();
                bool hidden = since.Count > 0 && since.Count(h => h.Motion >= VehicleMotion) * 2 >= since.Count;
                Describe(track, $"{(hidden ? "out of sight" : "stopped")} (last moved at {track.LastMoved:0.0}s)");
                if (hidden) _vanished.Add(track.Event);
                track.Event = null;
                track.RunsAfter = track.LastMoved;
            }
            return;
        }

        if (track.Event == null)
        {
            // The event starts when the vehicle started moving, not when it was first seen (it may have been
            // parked there for an hour).
            double start = history[runStart].Time;
            if (HomeBefore(track, runStart) is { } spot && detection.Box.IntersectionOverUnion(spot) >= LeftHome)
            {
                // It was standing still and hasn't got far yet: wait and see whether it leaves.
                Describe(track, "may be moving");
                track.Home = spot;
                track.PendingSince = time;
                track.PendingStart = start;
                return;
            }
            Describe(track, "moving");
            track.Event = JoinOrStart(track.Category, start, track);
        }
        track.LastMoved = time;
        Extend(track.Event, time, detection);
    }

    private void Extend(DetectedEvent e, double time, Detection detection)
    {
        e.End = Math.Max(e.End, time);
        if (detection.Score > e.Score)
        {
            e.Score = detection.Score;
            e.Box = detection.Box;
            e.BestAt = time;
        }
        EventChanged?.Invoke(e);
    }

    private void Describe(Track track, string what)
    {
        if (Diagnostics == null) return;
        Diagnostics($"{track.Category} track {track.Id} {what} at {track.LastSeen:0.0}s: " + string.Join(" ",
            track.History.TakeLast(24).Select(h => $"{h.Time:0.0}@{h.Box.CenterX:0.000},{h.Box.CenterY:0.000}/{h.Box.W:0.000}m{h.Motion:0.00}")));
    }

    /// <summary>
    /// People: how far they went, from the average of their first positions to the average of their latest,
    /// compared with their height; or how much bigger/smaller they got (walking towards or away from the camera).
    /// </summary>
    private bool HasMoved(Track track)
    {
        var start = Average(track.History.Take(Smoothing));
        var now = Average(track.History.TakeLast(Smoothing));
        double grown = Math.Abs(Math.Log(Math.Max(now.H, 1e-4) / Math.Max(start.H, 1e-4)));
        return Distance(now, start) / start.H >= 0.35 || grown >= 0.25;
    }

    /// <summary>
    /// Where the vehicle's current run of moving-looking sightings begins: an unbroken run, up to the latest
    /// sighting, where the picture under its box keeps changing and each box overlaps the one before (the vehicle
    /// itself moving). That leaves out a parked car's box hopping to the car next to it (no overlap, and no change
    /// under the new box). Returns the latest index when there's no run.
    /// </summary>
    private static int RunStart(Track track)
    {
        var history = track.History;
        int i = history.Count - 1;
        while (i > 0
               && history[i].Motion >= VehicleMotion
               && history[i - 1].Motion >= VehicleMotion
               && (history[i].Box.IntersectionOverUnion(history[i - 1].Box) > 0 || CameOutFurtherAlong(history, i))
               && history[i].Time - history[i - 1].Time <= 1.5
               && history[i - 1].Time > track.RunsAfter)
            i--;
        return i;
    }

    /// <summary>
    /// A vehicle that drove behind something (the pillar) comes out further along: its box no longer overlaps the
    /// one before, but it carries on the way it was already going. (A parked car's box hopping to the car next to it
    /// wasn't on its way anywhere before.)
    /// </summary>
    private static bool CameOutFurtherAlong(List<(double Time, NormBox Box, float Motion)> history, int i)
    {
        int first = i - 1;
        while (first > 0 && i - first < 3 && history[first - 1].Motion >= VehicleMotion
               && history[first].Time - history[first - 1].Time <= 1.5)
            first--;
        if (first == i - 1) return false;
        double before = history[i - 1].Box.CenterX - history[first].Box.CenterX;
        double jump = history[i].Box.CenterX - history[i - 1].Box.CenterX;
        return Math.Abs(before) >= 0.006 && Math.Sign(before) == Math.Sign(jump)
               && Math.Abs(history[i].Box.CenterY - history[i - 1].Box.CenterY) < Math.Abs(jump);
    }

    /// <summary>
    /// Where the vehicle stood still just before its current run (the picture under its box not changing), or null
    /// if it wasn't seen standing still (it drove into view, or was already moving).
    /// </summary>
    private static NormBox? HomeBefore(Track track, int runStart)
    {
        var history = track.History;
        double from = history[runStart].Time - HomeWindow;
        var before = history.Take(runStart).Where(h => h.Time >= from).TakeLast(6).ToList();
        if (before.Count < 2 || before.Count(h => h.Motion < VehicleMotion) * 4 < before.Count * 3) return null;
        return Average(before);
    }

    /// <summary>
    /// A vehicle starts moving when its run of moving-looking sightings is long enough and the box really went
    /// somewhere over it, from the average of its first two boxes to the average of its last two. Branches or a
    /// person passing in front of a parked car change the picture, but the box stays put.
    /// </summary>
    private bool StartsMoving(Track track, int runStart)
    {
        var history = track.History;
        if (history.Count - runStart < 4) return false;
        return Moved(Average(history.Skip(runStart).Take(2)), Average(history.TakeLast(2)), start: true);
    }

    /// <summary>
    /// A vehicle that's moving keeps moving while the latest sightings still continue its run and its box still
    /// shifts over the last couple of seconds. Once it's parked the box stays put, even with people getting out
    /// or walking past it.
    /// </summary>
    private bool KeepsMoving(Track track, int runStart)
    {
        var history = track.History;
        int last = history.Count - 1;
        if (last - runStart < 2) return false;
        int from = last;
        while (from > runStart && history[last].Time - history[from - 1].Time <= MovingWindow) from--;
        if (last - from < 2) return false;
        return Moved(Average(history.Skip(from).Take(2)), Average(history.TakeLast(2)), start: false);
    }

    /// <summary>
    /// Whether a vehicle's box went from <paramref name="first"/> to <paramref name="last"/> by driving. Small,
    /// distant boxes jitter a lot relative to their size (branches cover more or less of the car), so they also
    /// have to shift a real distance, as a whole (both side edges the same way; one whose single edge moves is a
    /// car being uncovered or covered). Only bigger ones may count by changing width (driving towards or away from
    /// the camera, or turning).
    /// </summary>
    private bool Moved(NormBox first, NormBox last, bool start)
    {
        double distance = Distance(last, first);
        double moved = distance / Math.Max(first.W * _aspect, first.H);
        double widthChange = Math.Abs(Math.Log(Math.Max(last.W, 1e-4) / Math.Max(first.W, 1e-4)));
        bool big = Math.Max(first.W, last.W) * _aspect >= 0.1;
        double leftShift = (last.X - first.X) * _aspect, rightShift = (last.Right - first.Right) * _aspect;
        bool shifted = big || (Math.Sign(leftShift) == Math.Sign(rightShift) && Math.Min(Math.Abs(leftShift), Math.Abs(rightShift)) >= 0.006);
        return start
            ? (moved >= 0.25 && distance >= 0.012 && shifted) || (big && widthChange >= 0.35)
            : (moved >= KeepMoving && distance >= 0.006 && shifted) || (big && widthChange >= KeepGrowing);
    }

    private static NormBox Average(IEnumerable<(double Time, NormBox Box, float Motion)> history)
    {
        var list = history.ToList();
        return new NormBox((float)list.Average(h => h.Box.X), (float)list.Average(h => h.Box.Y),
            (float)list.Average(h => h.Box.W), (float)list.Average(h => h.Box.H));
    }

    /// <summary>Distance between box centres in picture heights (sideways distances corrected for the picture's shape).</summary>
    private double Distance(NormBox a, NormBox b) =>
        Math.Sqrt(Square((a.CenterX - b.CenterX) * _aspect) + Square(a.CenterY - b.CenterY));

    private DetectedEvent JoinOrStart(DetectionCategory category, double start, Track track)
    {
        // Another moving object of the same kind at the same time, or a moment ago: the same event. Also a vehicle
        // moving again a little after one went out of sight while still moving (most likely the same one).
        var existing = _events.LastOrDefault(e => e.Category == category
            && start - e.End <= (_vanished.Contains(e) ? HiddenGap : MergeGap));
        if (existing != null)
        {
            // One coming back into view after the last one went out of sight is the same vehicle, not another.
            bool reappeared = _vanished.Contains(existing) && start > existing.End;
            existing.Start = Math.Min(existing.Start, start);
            if (track.LastEvent != existing && !reappeared) existing.Count++;
            _vanished.Remove(existing);
            return track.LastEvent = existing;
        }

        var created = new DetectedEvent { Category = category, Start = start, End = start, Box = track.LastBox, BestAt = track.LastSeen };
        _events.Add(created);
        EventStarted?.Invoke(created);
        return track.LastEvent = created;
    }

    private static double Square(double v) => v * v;

    /// <summary>The box touches the edge of the picture (what disappears there has left the picture).</summary>
    private static bool AtEdge(NormBox b) => b.X < 0.02f || b.Right > 0.98f || b.Y < 0.02f || b.Bottom > 0.98f;

    /// <summary>How much of the person's box <paramref name="person"/> lies over <paramref name="box"/>.</summary>
    private static float Overlap(NormBox person, NormBox box)
    {
        float ix = Math.Max(0, Math.Min(person.Right, box.Right) - Math.Max(person.X, box.X));
        float iy = Math.Max(0, Math.Min(person.Bottom, box.Bottom) - Math.Max(person.Y, box.Y));
        return person.W * person.H <= 0 ? 0 : ix * iy / (person.W * person.H);
    }

    private sealed class Track(int id, DetectionCategory category)
    {
        public int Id { get; } = id;
        public DetectionCategory Category { get; } = category;
        public List<(double Time, NormBox Box, float Motion)> History { get; } = [];
        public int Hits => History.Count;
        public double FirstSeen => History[0].Time;
        public double LastSeen => History[^1].Time;
        public NormBox LastBox => History[^1].Box;
        public bool Moving { get; set; }
        /// <summary>The event it's part of right now (vehicles: only while moving).</summary>
        public DetectedEvent? Event { get; set; }
        /// <summary>The last event it was part of, so moving again soon after continues it without counting twice.</summary>
        public DetectedEvent? LastEvent { get; set; }
        /// <summary>Vehicles: when it was last seen moving.</summary>
        public double LastMoved { get; set; } = double.NegativeInfinity;
        /// <summary>Vehicles: a run of moving-looking sightings only counts from after this time (after it stopped).</summary>
        public double RunsAfter { get; set; } = double.NegativeInfinity;
        /// <summary>Vehicles: where it was parked, while waiting to see whether it really leaves.</summary>
        public NormBox? Home { get; set; }
        /// <summary>Vehicles: when it seemed to start moving from <see cref="Home"/>, and when that movement began.</summary>
        public double PendingSince { get; set; }
        public double PendingStart { get; set; }

        public void Add(double time, Detection detection)
        {
            History.Add((time, detection.Box, detection.Motion));
            // Only the ends of the history matter for measuring movement.
            if (History.Count > 400) History.RemoveAt(Smoothing);
        }
    }
}
