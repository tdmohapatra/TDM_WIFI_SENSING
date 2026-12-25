namespace StarSensing.Dashboard.Models;

/// <summary>
/// Single floor inside an EnvironmentMap. The list-based structure on EnvironmentMap
/// allows multi-floor support later without breaking schema compatibility.
/// </summary>
public sealed class EnvironmentFloor
{
    public string FloorId { get; set; } = "floor-1";
    public string Name { get; set; } = "Ground Floor";
    public double ElevationMeters { get; set; }
    public double WidthMeters { get; set; } = 12.0;
    public double LengthMeters { get; set; } = 10.0;
    public double CeilingHeightMeters { get; set; } = 2.8;
    public List<EnvironmentWall> Walls { get; set; } = new();
    public List<EnvironmentObject> Objects { get; set; } = new();
    /// <summary>Optional user-calibrated map offsets by BSSID (references existing SQL bearings; never duplicates them).</summary>
    public Dictionary<string, ApCoordinateOverride> ApOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ApCoordinateOverride
{
    public double X { get; set; }
    public double Y { get; set; }
    public double HeightMeters { get; set; } = 1.5;
    public string Label { get; set; } = "";
}
