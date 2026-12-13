using Cronos;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;
using Parabellum.Infrastructure.Persistence;

namespace Parabellum.Infrastructure.Scheduling;

public interface ISyncRunHistoryReader
{
    Task<DateTimeOffset?> GetLastGoodSyncFinishedAtUtcAsync(CancellationToken cancellationToken = default);
}

internal sealed class EfCoreSyncRunHistoryReader(
    IDbContextFactory<ParabellumDbContext> dbContextFactory) : ISyncRunHistoryReader
{
    public async Task<DateTimeOffset?> GetLastGoodSyncFinishedAtUtcAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.SyncRuns
            .Where(x => x.Status == "succeeded" && x.FinishedAtUtc != null)
            .OrderByDescending(x => x.FinishedAtUtc)
            .Select(x => x.FinishedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
    }
}

public sealed class PluggySyncBackgroundService(
    IPluggySyncService syncService,
    ISyncRunHistoryReader syncRunHistoryReader,
    IOptions<PluggyOptions> pluggyOptions,
    IOptions<TelemetryOptions> telemetryOptions,
    TimeProvider timeProvider,
    ILogger<PluggySyncBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = pluggyOptions.Value;
        if (!options.EnableScheduledSync)
        {
            logger.LogInformation("Scheduled Pluggy synchronization is disabled via configuration.");
            return;
        }

        var schedule = CronExpression.Parse(options.SyncCron);
        var timeZone = BrazilTime.ResolveTimeZone(telemetryOptions.Value.TimeZoneId);

        logger.LogInformation(
            "Pluggy sync scheduler active using cron '{SyncCron}' in timezone '{TimeZoneId}'.",
            options.SyncCron,
            timeZone.Id);

        await RunStartupCatchUpIfNeededAsync(options, stoppingToken).ConfigureAwait(false);

        while (!stoppingToken.IsCancellationRequested)
        {
            var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
            var nextUtc = schedule.GetNextOccurrence(nowUtc, timeZone);
            if (!nextUtc.HasValue)
            {
                logger.LogWarning("Cron schedule '{SyncCron}' produced no future occurrence; stopping scheduler.", options.SyncCron);
                break;
            }

            var delay = nextUtc.Value - nowUtc;
            if (delay > TimeSpan.Zero)
            {
                logger.LogInformation(
                    "Next scheduled Pluggy synchronization at {NextLocal:yyyy-MM-dd HH:mm:ss zzz} ({TimeZoneId}).",
                    TimeZoneInfo.ConvertTime(new DateTimeOffset(nextUtc.Value, TimeSpan.Zero), timeZone),
                    timeZone.Id);

                await Task.Delay(delay, timeProvider, stoppingToken).ConfigureAwait(false);
            }

            await ExecuteSyncCycleAsync("schedule", stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task RunStartupCatchUpIfNeededAsync(PluggyOptions options, CancellationToken stoppingToken)
    {
        if (!options.EnableStartupCatchUp || options.StartupCatchUpThresholdHours <= 0)
        {
            return;
        }

        try
        {
            var lastGoodSyncUtc = await syncRunHistoryReader
                .GetLastGoodSyncFinishedAtUtcAsync(stoppingToken)
                .ConfigureAwait(false);

            var threshold = TimeSpan.FromHours(options.StartupCatchUpThresholdHours);
            var nowUtc = timeProvider.GetUtcNow();

            if (lastGoodSyncUtc is null || (nowUtc - lastGoodSyncUtc.Value) >= threshold)
            {
                logger.LogInformation(
                    "Running startup catch-up synchronization (last successful sync: {LastSyncUtc}, threshold: {ThresholdHours}h).",
                    lastGoodSyncUtc?.ToString("O") ?? "never",
                    options.StartupCatchUpThresholdHours);

                await ExecuteSyncCycleAsync("startup_catchup", stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown requested
        }
        catch (Exception ex)
        {
            ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "scheduler"));
            logger.LogError(
                ex,
                "Startup catch-up check failed: {RedactedMessage}. Continuing to scheduled cron loop.",
                SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    internal async Task ExecuteSyncCycleAsync(string triggerSource, CancellationToken stoppingToken)
    {
        try
        {
            var result = await syncService
                .SynchronizeAsync(new SyncRequest(triggerSource, FullHistory: false), stoppingToken)
                .ConfigureAwait(false);

            if (string.Equals(result.Status, "partial", StringComparison.OrdinalIgnoreCase))
            {
                var summary = FormatRedactedWarningsSummary(result.WarningsAndErrors);
                logger.LogError(
                    "Pluggy synchronization ({TriggerSource}) completed with PARTIAL status ({WarningCount} warning(s)/error(s)): {WarningsSummary}",
                    triggerSource,
                    result.WarningsAndErrors.Count,
                    summary);
            }
            else if (string.Equals(result.Status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                var summary = FormatRedactedWarningsSummary(result.WarningsAndErrors);
                logger.LogError(
                    "Pluggy synchronization ({TriggerSource}) FAILED ({WarningCount} warning(s)/error(s)): {WarningsSummary}",
                    triggerSource,
                    result.WarningsAndErrors.Count,
                    summary);
            }
        }
        catch (SyncAlreadyRunningException ex)
        {
            logger.LogInformation("Skipping {TriggerSource} sync cycle: {Reason}", triggerSource, SensitiveDataRedactor.Redact(ex.Message));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Treat transient failures (including paused Supabase free project or upstream outage) as recoverable
            ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "scheduler"));
            logger.LogError(
                ex,
                "Pluggy synchronization ({TriggerSource}) failed: {RedactedMessage}. Worker will retry on next cron window.",
                triggerSource,
                SensitiveDataRedactor.Redact(ex.Message));
        }
    }

    private static string FormatRedactedWarningsSummary(IReadOnlyList<string> warnings)
    {
        if (warnings.Count == 0)
        {
            return "no details";
        }

        var sample = warnings
            .Take(5)
            .Select(w => SensitiveDataRedactor.Redact(w));
        var joined = string.Join(" | ", sample);
        return warnings.Count > 5 ? $"{joined} (+{warnings.Count - 5} more)" : joined;
    }
}
