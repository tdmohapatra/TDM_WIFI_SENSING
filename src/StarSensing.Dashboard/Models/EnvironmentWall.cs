namespace StarSensing.Dashboard.Models;

/// <summary>User-defined wall segment in floor coordinates (meters, centered at origin 0,0).</summary>
public sealed class EnvironmentWall
{
    public string WallId { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "Wall";
    public double X1 { get; set; }
    public double Y1 { get; set; }
    public double X2 { get; set; }
    public double Y2 { get; set; }
    public double ThicknessMeters { get; set; } = 0.15;
    public double HeightMeters { get; set; } = 2.6;
    public string MaterialHint { get; set; } = "Drywall";
    public double AttenuationDbHint { get; set; } = 3.0;
    public bool UserDefined { get; set; } = true;
    public string? AssociatedDisturbanceId { get; set; }

    public double LengthMeters
    {
        get
        {
            double dx = X2 - X1, dy = Y2 - Y1;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }

    public double CenterX => (X1 + X2) * 0.5;
    public double CenterY => (Y1 + Y2) * 0.5;
}
