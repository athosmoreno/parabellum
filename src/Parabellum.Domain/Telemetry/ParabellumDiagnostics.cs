using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Parabellum.Domain.Telemetry;

public static class ParabellumDiagnostics
{
    public const string InstrumentationName = "Parabellum";
    public const string InstrumentationVersion = "1.0.0";

    private static long _lastSuccessfulSyncUnixSeconds;
    private static long _lastMeasuredDatabaseSizeBytes;
    private static TimeProvider _timeProvider = TimeProvider.System;

    public static ActivitySource ActivitySource { get; } = new(InstrumentationName, InstrumentationVersion);
    public static Meter Meter { get; } = new(InstrumentationName, InstrumentationVersion);

    public static Histogram<double> SyncDurationMs { get; } = Meter.CreateHistogram<double>(
        name: "parabellum.sync.duration_ms",
        unit: "ms",
        description: "Duration of Pluggy synchronization runs in milliseconds.");

    public static Counter<long> TransactionsProcessed { get; } = Meter.CreateCounter<long>(
        name: "parabellum.sync.transactions_processed",
        unit: "{transaction}",
        description: "Number of transactions processed during synchronization.");

    public static Counter<long> IntegrationErrors { get; } = Meter.CreateCounter<long>(
        name: "parabellum.integration.errors",
        unit: "{error}",
        description: "Errors encountered while communicating with external integrations.");

    public static ObservableGauge<double> LastSuccessfulSyncAgeSeconds { get; } = Meter.CreateObservableGauge(
        name: "parabellum.sync.last_success_age_seconds",
        observeValue: () =>
        {
            var lastUnix = Interlocked.Read(ref _lastSuccessfulSyncUnixSeconds);
            if (lastUnix <= 0)
            {
                return -1d;
            }

            var nowUnix = Volatile.Read(ref _timeProvider).GetUtcNow().ToUnixTimeSeconds();
            return Math.Max(0d, nowUnix - lastUnix);
        },
        unit: "s",
        description: "Seconds elapsed since the last successful synchronization run.");

    public static ObservableGauge<long> DatabaseSizeBytes { get; } = Meter.CreateObservableGauge(
        name: "parabellum.supabase.db_size_bytes",
        observeValue: () => Interlocked.Read(ref _lastMeasuredDatabaseSizeBytes),
        unit: "By",
        description: "Latest measured PostgreSQL database size in bytes.");

    public static void ConfigureTimeProvider(TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        Volatile.Write(ref _timeProvider, timeProvider);
    }

    public static void RecordSuccessfulSyncTimestamp(DateTimeOffset timestampUtc)
        => Interlocked.Exchange(ref _lastSuccessfulSyncUnixSeconds, timestampUtc.ToUnixTimeSeconds());

    public static void RecordDatabaseSizeBytes(long sizeBytes)
        => Interlocked.Exchange(ref _lastMeasuredDatabaseSizeBytes, sizeBytes);
}
