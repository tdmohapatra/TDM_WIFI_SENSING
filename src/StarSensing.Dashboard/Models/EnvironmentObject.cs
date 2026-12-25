namespace StarSensing.Dashboard.Models;

public enum EnvironmentObjectKind
{
    Room = 0,
    Door = 1,
    Window = 2,
    Furniture = 3,
    Obstacle = 4
}

/// <summary>
/// User-defined room boundary, door, window, furniture item, or manual obstacle.
/// All items carry UserDefined = true to distinguish from RF-inferred observations.
/// </summary>
public sealed class EnvironmentObject
{
    public string ObjectId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public EnvironmentObjectKind Kind { get; set; } = EnvironmentObjectKind.Furniture;
    public string Name { get; set; } = "Object";
    public double X { get; set; }
    public double Y { get; set; }
    public double WidthMeters { get; set; } = 1.2;
    public double DepthMeters { get; set; } = 0.7;
    public double HeightMeters { get; set; } = 0.8;
    public double RotationDeg { get; set; }
    public string ColorHex { get; set; } = "#334155";
    public string MaterialHint { get; set; } = "Wood";
    public string Notes { get; set; } = "";
    public bool UserDefined { get; set; } = true;
    /// <summary>Optional user-assigned link to an RF disturbance ID (keeps observation separate from interpretation).</summary>
    public string? AssociatedDisturbanceId { get; set; }
}
