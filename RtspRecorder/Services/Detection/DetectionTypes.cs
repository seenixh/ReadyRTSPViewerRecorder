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
}

/// <summary>Detection settings (from the Detection tab).</summary>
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
