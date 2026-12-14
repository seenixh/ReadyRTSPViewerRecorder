using RtspRecorder.Services.Detection;

namespace RtspRecorder.Services;

/// <summary>Settings for finding people and vehicles (the Detection card).</summary>
public sealed class DetectionSettings
{
    /// <summary>Look for people and vehicles while recording.</summary>
    public bool Enabled { get; set; } = true;

    public bool People { get; set; } = true;
    public bool Vehicles { get; set; } = true;
    public bool Animals { get; set; }

    /// <summary>0 = fewer marks (only clear sightings), 1 = normal, 2 = more (also unclear, distant ones).</summary>
    public int Sensitivity { get; set; } = 1;

    /// <summary>Use the graphics card when possible (faster, so it can look closer).</summary>
    public bool UseGraphicsCard { get; set; } = true;

    /// <summary>Part of the picture (shares of it) also looked at in full detail; null for none.</summary>
    public NormBox? CloseUp { get; set; }

    /// <summary>Parts of the picture (shares of it) where nothing is marked, such as a busy street. Empty for none.</summary>
    public List<NormBox> IgnoreAreas { get; set; } = [];

    public DetectionOptions ToOptions() => (Sensitivity switch
    {
        0 => new DetectionOptions { People = People, Vehicles = Vehicles, Animals = Animals, PersonScore = 0.55f, VehicleScore = 0.60f, AnimalScore = 0.60f },
        2 => new DetectionOptions { People = People, Vehicles = Vehicles, Animals = Animals, PersonScore = 0.30f, VehicleScore = 0.35f, AnimalScore = 0.40f },
        _ => new DetectionOptions { People = People, Vehicles = Vehicles, Animals = Animals },
    }) with { CloseUp = CloseUp, Ignore = (IgnoreAreas ?? []).ToList() };

    public bool Shows(DetectionCategory category) => category switch
    {
        DetectionCategory.Person => People,
        DetectionCategory.Vehicle => Vehicles,
        _ => Animals,
    };
}
