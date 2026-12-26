using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;

namespace StarSensing.Launcher;

public sealed record SqlInstanceInfo(string ServiceName, string DisplayName, string ServerAddress, string Status)
{
    public string Label => $"{ServiceName} ({Status}) → {ServerAddress}";
    public override string ToString() => Label;
}

public sealed record SqlValidationResult(
    bool Connected,
    bool DatabaseExists,
    bool HasCreatePermission,
    IReadOnlyList<string> ExistingTables,
    IReadOnlyList<string> MissingTables,
    string Message);

/// <summary>
/// Discovers installed SQL Server instances, tests connectivity & permissions, initializes schema
/// non-destructively (IF OBJECT_ID IS NULL), and writes password-safe connection config.
/// </summary>
public sealed class SqlSetupService
{
    public static readonly string[] RequiredTables =
    [
        "Measurements", "AccessPoints", "WiFi_Features", "Motion_Events", "Zone_State",
        "Environment_Batches", "Rf_Disturbances", "Labeled_Sessions", "Locations", "LocationSignals",
        "RouterBearings", "MapSettings"
    ];

    public async Task<IReadOnlyList<SqlInstanceInfo>> DetectInstancesAsync()
    {
        var results = new List<SqlInstanceInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -Command \"Get-Service -Name 'MSSQLSERVER','MSSQL$*' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name + '|' + $_.DisplayName + '|' + $_.Status }\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var p = Process.Start(psi);
            if (p == null) return results;
            string output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            foreach (var raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = raw.Split('|');
                if (parts.Length < 3) continue;
                string svc = parts[0].Trim();
                string disp = parts[1].Trim();
                string status = parts[2].Trim();
                string addr = svc.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
                    ? "localhost"
                    : $"localhost\\{svc.Replace("MSSQL$", "", StringComparison.OrdinalIgnoreCase)}";
                results.Add(new SqlInstanceInfo(svc, disp, addr, status));
            }
        }
        catch { }
        return results;
    }

    public static string BuildConnectionString(string server, string database, bool useWindowsAuth, string? sqlUser, string? sqlPassword)
    {
        var b = new SqlConnectionStringBuilder
        {
            DataSource = string.IsNullOrWhiteSpace(server) ? "localhost" : server.Trim(),
            InitialCatalog = string.IsNullOrWhiteSpace(database) ? "StarSensing" : database.Trim(),
            TrustServerCertificate = true,
            Encrypt = false,
            ConnectTimeout = 4
        };
        if (useWindowsAuth)
        {
            b.IntegratedSecurity = true;
        }
        else
        {
            b.IntegratedSecurity = false;
            b.UserID = sqlUser?.Trim() ?? "";
            b.Password = sqlPassword ?? "";
        }
        return b.ConnectionString;
    }

    public async Task<SqlValidationResult> ValidateAsync(string server, string database, bool useWindowsAuth, string? sqlUser, string? sqlPassword, CancellationToken ct = default)
    {
        string dbName = string.IsNullOrWhiteSpace(database) ? "StarSensing" : database.Trim();
        string masterCs = BuildConnectionString(server, "master", useWindowsAuth, sqlUser, sqlPassword);
        var existing = new List<string>();
        var missing = new List<string>(RequiredTables);

        try
        {
            await using var master = new SqlConnection(masterCs);
            await master.OpenAsync(ct);

            bool dbExists;
            bool canCreateDb;
            await using (var cmd = master.CreateCommand())
            {
                cmd.CommandText = "SELECT CASE WHEN DB_ID(@db) IS NOT NULL THEN 1 ELSE 0 END, ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE'), 0);";
                cmd.Parameters.AddWithValue("@db", dbName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                dbExists = r.GetInt32(0) == 1;
                canCreateDb = r.GetInt32(1) == 1;
            }

            if (!dbExists)
                return new SqlValidationResult(true, false, canCreateDb, existing, missing,
                    $"Connected to '{server}', but database '{dbName}' does not exist yet.");

            string dbCs = BuildConnectionString(server, dbName, useWindowsAuth, sqlUser, sqlPassword);
            await using var conn = new SqlConnection(dbCs);
            await conn.OpenAsync(ct);
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' AND TABLE_TYPE = 'BASE TABLE';";
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var name = r.GetString(0);
                    existing.Add(name);
                    missing.RemoveAll(m => m.Equals(name, StringComparison.OrdinalIgnoreCase));
                }
            }

            string msg = missing.Count == 0
                ? $"Connected OK — '{dbName}' has all {RequiredTables.Length} required tables."
                : $"Connected OK — '{dbName}' exists ({missing.Count} table(s) missing; non-destructive init available).";

            return new SqlValidationResult(true, true, canCreateDb, existing, missing, msg);
        }
        catch (SqlException ex)
        {
            return new SqlValidationResult(false, false, false, existing, missing, $"SQL error ({ex.Number}): {ex.Message}");
        }
        catch (Exception ex)
        {
            return new SqlValidationResult(false, false, false, existing, missing, $"Connection failed: {ex.Message}");
        }
    }

    public async Task<string> EnsureDatabaseAndSchemaAsync(string server, string database, bool useWindowsAuth, string? sqlUser, string? sqlPassword, CancellationToken ct = default)
    {
        string dbName = string.IsNullOrWhiteSpace(database) ? "StarSensing" : database.Trim();
        string safeDb = dbName.Replace("]", "]]");
        string masterCs = BuildConnectionString(server, "master", useWindowsAuth, sqlUser, sqlPassword);

        await using (var master = new SqlConnection(masterCs))
        {
            await master.OpenAsync(ct);
            await using var cmd = master.CreateCommand();
            cmd.CommandText = $"IF DB_ID(N'{dbName.Replace("'", "''")}') IS NULL CREATE DATABASE [{safeDb}];";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        string dbCs = BuildConnectionString(server, dbName, useWindowsAuth, sqlUser, sqlPassword);
        await using (var conn = new SqlConnection(dbCs))
        {
            await conn.OpenAsync(ct);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                IF OBJECT_ID(N'dbo.Locations', N'U') IS NULL
                CREATE TABLE dbo.Locations (
                    LocationId UNIQUEIDENTIFIER NOT NULL PRIMARY KEY,
                    Name NVARCHAR(256) NOT NULL, Latitude FLOAT NULL, Longitude FLOAT NULL,
                    SignalCount INT NOT NULL, CreatedAt DATETIME2 NOT NULL
                );
                IF OBJECT_ID(N'dbo.LocationSignals', N'U') IS NULL
                CREATE TABLE dbo.LocationSignals (
                    Id BIGINT IDENTITY(1,1) PRIMARY KEY, LocationId UNIQUEIDENTIFIER NOT NULL,
                    Ssid NVARCHAR(256) NOT NULL, Bssid NVARCHAR(64) NOT NULL, RssiDbm INT NOT NULL,
                    SignalQuality INT NOT NULL, DistanceMeters FLOAT NOT NULL, DirectionDeg FLOAT NOT NULL,
                    Band NVARCHAR(16) NULL, Channel INT NOT NULL DEFAULT 0
                );
                IF OBJECT_ID(N'dbo.RouterBearings', N'U') IS NULL
                CREATE TABLE dbo.RouterBearings (
                    Bssid NVARCHAR(64) NOT NULL PRIMARY KEY, BearingDeg FLOAT NOT NULL,
                    Source NVARCHAR(32) NOT NULL, UpdatedAt DATETIME2 NOT NULL
                );
                IF OBJECT_ID(N'dbo.MapSettings', N'U') IS NULL
                CREATE TABLE dbo.MapSettings (
                    SettingKey NVARCHAR(64) NOT NULL PRIMARY KEY, SettingValue FLOAT NOT NULL
                );
                IF OBJECT_ID(N'dbo.Rf_Disturbances', N'U') IS NULL
                CREATE TABLE dbo.Rf_Disturbances (
                    Id BIGINT IDENTITY(1,1) PRIMARY KEY, BatchId NVARCHAR(64) NOT NULL,
                    TimestampMs BIGINT NOT NULL, DisturbanceId NVARCHAR(64) NOT NULL,
                    Bssid NVARCHAR(64) NOT NULL, Label NVARCHAR(64) NOT NULL,
                    X FLOAT NOT NULL, Y FLOAT NOT NULL, Score FLOAT NOT NULL,
                    AttenuationDb FLOAT NOT NULL, SupportingApCount INT NOT NULL,
                    IsPersistent BIT NOT NULL, DurationMs BIGINT NOT NULL, IsUncertain BIT NOT NULL
                );";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        return $"Database '{dbName}' checked and missing Dashboard/disturbance tables initialized (no data deleted). Engine will ensure remaining core sensing tables on startup.";
    }

    /// <summary>
    /// Writes connection configuration to appsettings.json and .env.
    /// For SQL Authentication, passwords are stored ONLY via Windows DPAPI SecretStore — NEVER plaintext!
    /// </summary>
    public static void SaveConfiguration(ServicePaths paths, string server, string database, string serviceName, bool useWindowsAuth, string? sqlUser, string? sqlPassword)
    {
        if (!useWindowsAuth && !string.IsNullOrEmpty(sqlPassword))
            SecretStore.SaveSqlPassword(sqlPassword);
        else if (useWindowsAuth)
            SecretStore.ClearSqlPassword();

        // Build password-free connection template safely (no manual string interpolation injection).
        var csBuilder = new SqlConnectionStringBuilder
        {
            DataSource = string.IsNullOrWhiteSpace(server) ? "localhost" : server.Trim(),
            InitialCatalog = string.IsNullOrWhiteSpace(database) ? "StarSensing" : database.Trim(),
            TrustServerCertificate = true,
            Encrypt = false
        };
        if (useWindowsAuth)
            csBuilder.IntegratedSecurity = true;
        else
        {
            csBuilder.IntegratedSecurity = false;
            csBuilder.UserID = sqlUser?.Trim() ?? "";
        }
        string fileCs = csBuilder.ConnectionString;

        UpdateAppSettings(Path.Combine(paths.RootDir, "src", "StarSensing.Engine", "appsettings.json"), fileCs);
        UpdateAppSettings(Path.Combine(paths.RootDir, "src", "StarSensing.Dashboard", "appsettings.json"), fileCs);
        if (paths.EngineWorkDir != null) UpdateAppSettings(Path.Combine(paths.EngineWorkDir, "appsettings.json"), fileCs);
        if (paths.DashboardWorkDir != null) UpdateAppSettings(Path.Combine(paths.DashboardWorkDir, "appsettings.json"), fileCs);

        if (!paths.IsPortableMode)
        {
            UpdateDotEnv(Path.Combine(paths.RootDir, ".env"), new Dictionary<string, string>
            {
                ["SQL_SERVER"] = server,
                ["SQL_DATABASE"] = database,
                ["SQL_SERVICE_NAME"] = serviceName,
                ["SQL_AUTH_MODE"] = useWindowsAuth ? "Windows" : "Sql",
                ["SQL_USER"] = useWindowsAuth ? "" : (sqlUser ?? ""),
                ["SQL_CONNECTION_STRING"] = fileCs
            });
        }

        // Update live in-memory launcher env so spawned Engine/Dashboard/Python receive full connection string.
        paths.EnvVars["SQL_SERVICE_NAME"] = serviceName;
        paths.EnvVars["SQL_SERVER"] = server;
        paths.EnvVars["SQL_DATABASE"] = database;
        paths.EnvVars["SQL_AUTH_MODE"] = useWindowsAuth ? "Windows" : "Sql";
        paths.EnvVars["SQL_USER"] = useWindowsAuth ? "" : (sqlUser ?? "");
        paths.EnvVars["SQL_CONNECTION_STRING"] = fileCs;
    }

    private static void UpdateAppSettings(string path, string connectionString)
    {
        if (!File.Exists(path)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            if (node["ConnectionStrings"] is not JsonObject connObj)
            {
                connObj = new JsonObject();
                node["ConnectionStrings"] = connObj;
            }
            connObj["StarSensing"] = connectionString;
            File.WriteAllText(path, node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static void UpdateDotEnv(string path, Dictionary<string, string> updates)
    {
        try
        {
            var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : new List<string>();
            var handled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < lines.Count; i++)
            {
                var trimmed = lines[i].Trim();
                int eq = trimmed.IndexOf('=');
                if (eq <= 0 || trimmed.StartsWith('#')) continue;
                string key = trimmed[..eq].Trim();
                if (updates.TryGetValue(key, out var val))
                {
                    lines[i] = $"{key}={(val ?? "").Replace("\r", "").Replace("\n", "")}";
                    handled.Add(key);
                }
            }
            foreach (var kv in updates)
            {
                if (!handled.Contains(kv.Key))
                    lines.Add($"{kv.Key}={(kv.Value ?? "").Replace("\r", "").Replace("\n", "")}");
            }
            File.WriteAllLines(path, lines);
        }
        catch { }
    }
}
