using System.Text.Json.Serialization;

namespace RtspRecorder.Services.Detection;

/// <summary>What was seen moving.</summary>
public enum DetectionCategory
{
    Person,
    Vehicle,
    Animal,
}

/// <summary>A box on the picture, as shares of its width and height (0..1).</summary>
public readonly record struct NormBox(float X, float Y, float W, float H)
{
    [JsonIgnore] public float CenterX => X + W / 2;
    [JsonIgnore] public float CenterY => Y + H / 2;
    [JsonIgnore] public float Right => X + W;
    [JsonIgnore] public float Bottom => Y + H;

    public float IntersectionOverUnion(NormBox other)
    {
        float ix = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(X, other.X));
        float iy = Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Y, other.Y));
        float inter = ix * iy;
        float union = W * H + other.W * other.H - inter;
        return union <= 0 ? 0 : inter / union;
    }
}

/// <summary>
/// One object the model found in one frame. <see cref="Motion"/> is the share of its box that changed since a
/// moment ago (see <see cref="MotionMeter"/>).
/// </summary>
public readonly record struct Detection(DetectionCategory Category, float Score, NormBox Box, float Motion = 0);

/// <summary>
/// Something moving for a while: a person walking, a vehicle driving. Times are seconds from the start of the
/// recording file the event belongs to.
/// </summary>
public sealed record DetectedEvent
{
    public DetectionCategory Category { get; init; }
    public double Start { get; set; }
    public double End { get; set; }
    /// <summary>The model's best confidence for it (0..1).</summary>
    public float Score { get; set; }
    /// <summary>How many separate people / vehicles were part of it.</summary>
    public int Count { get; set; } = 1;
    /// <summary>Where it was when the model was most sure (for showing what was seen).</summary>
    public NormBox Box { get; set; }
    /// <summary>
    /// When (seconds, like <see cref="Start"/>) the model was most sure: the moment <see cref="Box"/> is from, and the
    /// picture shown for it. Null in results saved before version 1.11.
    /// </summary>
    public double? BestAt { get; set; }
}

/// <summary>Detection settings (from the Detection card).</summary>
public sealed record DetectionOptions
{
    public bool People { get; init; } = true;
    public bool Vehicles { get; init; } = true;
    public bool Animals { get; init; }

    /// <summary>Lowest model confidence that counts, per category.</summary>
    public float PersonScore { get; init; } = 0.40f;
    public float VehicleScore { get; init; } = 0.45f;
    public float AnimalScore { get; init; } = 0.50f;

    /// <summary>Frames analysed per second of video.</summary>
    public double FramesPerSecond { get; init; } = 3;

    /// <summary>
    /// Part of the picture (shares of it) also looked at in full detail, where people and vehicles are small (the far
    /// side of a parking lot). Null for none.
    /// </summary>
    public NormBox? CloseUp { get; init; }

    /// <summary>Parts of the picture (shares of it) where nothing is marked, such as a busy street.</summary>
    public IReadOnlyList<NormBox> Ignore { get; init; } = [];

    /// <summary>
    /// The camera can be turned or zoomed: nothing new is marked while it does, as everything in the picture moves then.
    /// </summary>
    public bool CameraMoves { get; init; }

    /// <summary>
    /// It stands in an area to ignore: the middle of its bottom edge (where it touches the ground) is inside one. A
    /// car on the street is ignored; a person on the lawn in front of it isn't, even if their head is over the street.
    /// </summary>
    public bool IsIgnored(NormBox box) => IsInAny(Ignore, box);

    public static bool IsInAny(IReadOnlyList<NormBox>? areas, NormBox box)
    {
        if (areas == null) return false;
        float x = box.CenterX, y = Math.Min(box.Bottom, 1f);
        foreach (var a in areas)
        {
            if (x >= a.X && x <= a.Right && y >= a.Y && y <= a.Bottom) return true;
        }
        return false;
    }

    public bool Wants(DetectionCategory c) => c switch
    {
        DetectionCategory.Person => People,
        DetectionCategory.Vehicle => Vehicles,
        _ => Animals,
    };

    public float MinScore(DetectionCategory c) => c switch
    {
        DetectionCategory.Person => PersonScore,
        DetectionCategory.Vehicle => VehicleScore,
        _ => AnimalScore,
    };
}
