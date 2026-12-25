namespace StarSensing.Dashboard.Models;

public sealed class MotionTrailSample
{
    public string ZoneId { get; init; } = "";
    public double NormalizedX { get; init; }
    public double NormalizedY { get; init; }
    public float Strength { get; init; }
    public float Age { get; set; }
    public long Sequence { get; init; }
    public bool IsObstacle { get; init; }
    /// <summary>True for inferred zone transitions rather than direct per-AP observations.</summary>
    public bool IsInferred { get; init; }
    public bool IsUncertain { get; init; }
    public string Label { get; init; } = "";
    public long TimestampMs { get; init; }
}
