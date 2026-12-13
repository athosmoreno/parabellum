using System.ComponentModel.DataAnnotations;

namespace Parabellum.Application.Configuration;

public sealed class DatabaseOptions
{
    public const string SectionName = "Database";

    public string ConnectionString { get; set; } = string.Empty;
    public string? DirectConnectionString { get; set; }
    public bool AutoMigrateOnStartup { get; set; }
    [Range(7, 3650)]
    public int SyncRunRetentionDays { get; set; } = 90;

    public string ResolveMigrationConnectionString()
        => !string.IsNullOrWhiteSpace(DirectConnectionString)
            ? DirectConnectionString
            : ConnectionString;
}

public sealed class PluggyOptions
{
    public const string SectionName = "Pluggy";
    public const int MeuPluggyMaxConnections = 5;

    [Url]
    public string BaseUrl { get; set; } = "https://api.pluggy.ai";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;

    public List<string> ItemIds { get; set; } = [];
    public string? ItemIdsCsv { get; set; }

    [Range(7, 365)]
    public int IncrementalLookbackDays { get; set; } = 45;

    [Range(1, 90)]
    public int PendingExpirationDays { get; set; } = 10;

    public string SyncCron { get; set; } = "0 */6 * * *";
    public bool EnableScheduledSync { get; set; } = true;

    public IReadOnlyList<string> GetDistinctItemIds()
    {
        var combined = new List<string>(ItemIds);
        if (!string.IsNullOrWhiteSpace(ItemIdsCsv))
        {
            combined.AddRange(
                ItemIdsCsv.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return combined
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

public sealed class TelemetryOptions
{
    public const string SectionName = "Telemetry";

    [Required]
    public string ServiceName { get; set; } = "parabellum-worker";

    public string TimeZoneId { get; set; } = "America/Sao_Paulo";
    public string? OtlpEndpoint { get; set; }
    public string? OtlpHeaders { get; set; }
}
