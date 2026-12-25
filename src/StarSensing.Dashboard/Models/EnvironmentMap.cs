namespace StarSensing.Dashboard.Models;

/// <summary>Versioned Digital Twin environment container supporting multiple floors and named maps.</summary>
public sealed class EnvironmentMap
{
    public const int CurrentSchemaVersion = 1;

    public string EnvironmentId { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "Default Room";
    public string Description { get; set; } = "USER-DEFINED GEOMETRY (not detected from Wi-Fi RSSI)";
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string ActiveFloorId { get; set; } = "floor-1";
    public List<EnvironmentFloor> Floors { get; set; } = new();
    public EnvironmentDisplaySettings Display { get; set; } = new();

    public EnvironmentFloor GetActiveFloor()
    {
        if (Floors.Count == 0)
            Floors.Add(new EnvironmentFloor());
        return Floors.FirstOrDefault(f => string.Equals(f.FloorId, ActiveFloorId, StringComparison.OrdinalIgnoreCase))
               ?? Floors[0];
    }
}

public sealed class EnvironmentDisplaySettings
{
    public double GridStepMeters { get; set; } = 1.0;
    public bool ShowGrid { get; set; } = true;
    public bool ShowWalls { get; set; } = true;
    public bool ShowObjects { get; set; } = true;
    public bool ShowAps { get; set; } = true;
    public bool ShowCoverage { get; set; } = true;
    public bool ShowMotion { get; set; } = true;
    public bool ShowDisturbances { get; set; } = true;
    public bool ShowHistory { get; set; } = true;
}

public sealed record EnvironmentMapSummary(string EnvironmentId, string Name, DateTimeOffset UpdatedAt, double WidthMeters, double LengthMeters)
{
    public override string ToString() => Name;
}
