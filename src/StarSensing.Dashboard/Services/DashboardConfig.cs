using System.IO;
using System.Text.Json;

namespace StarSensing.Dashboard.Services;

/// <summary>
/// Centralized runtime configuration for Dashboard SQL and Engine gRPC endpoints.
/// Priority: environment variables -> appsettings.json beside the executable -> localhost defaults.
/// </summary>
public static class DashboardConfig
{
    public const string DefaultConnectionString =
        "Server=localhost;Database=StarSensing;Trusted_Connection=True;TrustServerCertificate=True;Encrypt=False;";

    public const string DefaultEngineGrpcUrl = "http://localhost:5050";

    private static readonly Lazy<Settings> _settings = new(LoadSettings);

    public static string ConnectionString =>
        FirstNonEmpty(
            Environment.GetEnvironmentVariable("STAR_SENSING_CS"),
            Environment.GetEnvironmentVariable("SQL_CONNECTION_STRING"),
            _settings.Value.ConnectionString,
            DefaultConnectionString);

    public static string EngineGrpcUrl =>
        FirstNonEmpty(
            Environment.GetEnvironmentVariable("DASHBOARD_GRPC_URL"),
            Environment.GetEnvironmentVariable("ENGINE_GRPC_URL"),
            _settings.Value.EngineGrpcUrl,
            DefaultEngineGrpcUrl);

    private static Settings LoadSettings()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
            if (!File.Exists(path)) return new Settings();

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;

            string? cs = null;
            if (root.TryGetProperty("ConnectionStrings", out var connSec) &&
                connSec.TryGetProperty("StarSensing", out var csElem))
            {
                cs = csElem.GetString();
            }

            string? grpcUrl = null;
            if (root.TryGetProperty("EngineGrpcUrl", out var urlElem))
                grpcUrl = urlElem.GetString();

            return new Settings(cs, grpcUrl);
        }
        catch
        {
            return new Settings();
        }
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return string.Empty;
    }

    private readonly record struct Settings(string? ConnectionString = null, string? EngineGrpcUrl = null);
}
