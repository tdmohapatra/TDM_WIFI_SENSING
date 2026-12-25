namespace StarSensing.Core.Models;

/// <summary>
/// Conservative RF disturbance or possible obstacle-change observation.
/// Does not claim physical object shape, material, or exact coordinates.
/// </summary>
public sealed class RfDisturbance
{
    public string Id { get; set; } = string.Empty;
    public string Bssid { get; set; } = string.Empty;
    public string Label { get; set; } = "INSUFFICIENT EVIDENCE";
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double Score { get; set; }
    public double AttenuationDb { get; set; }
    public int SupportingApCount { get; set; }
    public bool IsPersistent { get; set; }
    public long DurationMs { get; set; }
    public bool IsUncertain { get; set; } = true;
}
