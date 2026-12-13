using System.Net;
using System.Net.Sockets;
using Cronos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Domain.Services;

namespace Parabellum.Infrastructure.Configuration;

public sealed class DatabaseOptionsValidator(IConfiguration? configuration = null) : IValidateOptions<DatabaseOptions>
{
    public ValidateOptionsResult Validate(string? name, DatabaseOptions options)
    {
        var failures = new List<string>();
        var resolvedConnection = !string.IsNullOrWhiteSpace(options.ConnectionString)
            ? options.ConnectionString
            : configuration?.GetConnectionString("Database");

        if (string.IsNullOrWhiteSpace(resolvedConnection))
        {
            failures.Add("Database:ConnectionString (or ConnectionStrings:Database) is required.");
        }

        if (options.SyncRunRetentionDays is < 7 or > 3650)
        {
            failures.Add("Database:SyncRunRetentionDays must be between 7 and 3650.");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}

public sealed class PluggyOptionsValidator(IHostEnvironment? hostEnvironment = null) : IValidateOptions<PluggyOptions>
{
    public ValidateOptionsResult Validate(string? name, PluggyOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ClientId))
        {
            failures.Add("Pluggy:ClientId is required.");
        }

        if (string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            failures.Add("Pluggy:ClientSecret is required.");
        }

        var distinctItemIds = options.GetDistinctItemIds();
        if (distinctItemIds.Count == 0)
        {
            failures.Add("At least one Pluggy itemId must be configured via Pluggy:ItemIds or Pluggy:ItemIdsCsv.");
        }
        else if (distinctItemIds.Count > PluggyOptions.MeuPluggyMaxConnections)
        {
            failures.Add($"Meu Pluggy personal use supports at most {PluggyOptions.MeuPluggyMaxConnections} itemIds.");
        }

        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri))
        {
            failures.Add("Pluggy:BaseUrl must be an absolute URL.");
        }
        else if (string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            // Valid HTTPS endpoint
        }
        else if (string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            var allowHttpLoopback = hostEnvironment is not null &&
                                    !hostEnvironment.IsProduction() &&
                                    baseUri.IsLoopback;
            if (!allowHttpLoopback)
            {
                failures.Add("Pluggy:BaseUrl must use HTTPS (HTTP is permitted only for localhost in non-Production environments).");
            }
        }
        else
        {
            failures.Add("Pluggy:BaseUrl must use HTTPS.");
        }

        if (string.IsNullOrWhiteSpace(options.SyncCron) || !CronExpression.TryParse(options.SyncCron, out _))
        {
            failures.Add($"Pluggy:SyncCron '{options.SyncCron}' is not a valid 5-field cron expression.");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}

public sealed class TelemetryOptionsValidator : IValidateOptions<TelemetryOptions>
{
    public ValidateOptionsResult Validate(string? name, TelemetryOptions options)
    {
        var failures = new List<string>();

        if (string.IsNullOrWhiteSpace(options.ServiceName))
        {
            failures.Add("Telemetry:ServiceName is required.");
        }

        try
        {
            _ = BrazilTime.ResolveTimeZone(options.TimeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            failures.Add("Telemetry:TimeZoneId must be a valid IANA or Windows timezone identifier.");
        }

        if (!string.IsNullOrWhiteSpace(options.OtlpEndpoint))
        {
            if (!Uri.TryCreate(options.OtlpEndpoint, UriKind.Absolute, out var otlpUri))
            {
                failures.Add("Telemetry:OtlpEndpoint must be a valid absolute URL.");
            }
            else if (string.Equals(otlpUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                // Valid HTTPS OTLP endpoint
            }
            else if (string.Equals(otlpUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                if (!IsLocalOrInternalHost(otlpUri))
                {
                    failures.Add("Telemetry:OtlpEndpoint must use HTTPS unless targeting a localhost or internal network host.");
                }
            }
            else
            {
                failures.Add("Telemetry:OtlpEndpoint must use HTTP or HTTPS.");
            }
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }

    internal static bool IsLocalOrInternalHost(Uri uri)
    {
        if (uri.IsLoopback)
        {
            return true;
        }

        var host = uri.DnsSafeHost;
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out var ip))
        {
            if (IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                var bytes = ip.GetAddressBytes();
                // 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, 169.254.0.0/16
                return bytes[0] == 10 ||
                       (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                       (bytes[0] == 192 && bytes[1] == 168) ||
                       (bytes[0] == 169 && bytes[1] == 254);
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // Link-local (fe80::/10) or unique local address (fc00::/7)
                var bytes = ip.GetAddressBytes();
                return ip.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;
            }

            return false;
        }

        // Single-label Docker/Compose service hostname (e.g. "openobserve") or explicit internal suffixes
        return !host.Contains('.', StringComparison.Ordinal) ||
               host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".cluster.local", StringComparison.OrdinalIgnoreCase);
    }
}
