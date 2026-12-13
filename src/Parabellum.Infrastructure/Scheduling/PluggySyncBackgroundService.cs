using Cronos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;

namespace Parabellum.Infrastructure.Scheduling;

public sealed class PluggySyncBackgroundService(
    IPluggySyncService syncService,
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

        CronExpression schedule;
        try
        {
            schedule = CronExpression.Parse(options.SyncCron);
        }
        catch (CronFormatException ex)
        {
            logger.LogError(ex, "Invalid Pluggy:SyncCron expression '{SyncCron}'. Falling back to '0 */6 * * *'.", options.SyncCron);
            schedule = CronExpression.Parse("0 */6 * * *");
        }

        var timeZone = BrazilTime.ResolveTimeZone(telemetryOptions.Value.TimeZoneId);
        logger.LogInformation(
            "Pluggy sync scheduler active using cron '{SyncCron}' in timezone '{TimeZoneId}'.",
            options.SyncCron,
            timeZone.Id);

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

            try
            {
                var result = await syncService
                    .SynchronizeAsync(new SyncRequest("schedule", FullHistory: false), stoppingToken)
                    .ConfigureAwait(false);

                if (string.Equals(result.Status, "partial", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogError(
                        "Scheduled Pluggy synchronization completed with PARTIAL status ({WarningCount} warning(s)/error(s)).",
                        result.WarningsAndErrors.Count);
                }
                else if (string.Equals(result.Status, "failed", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogError(
                        "Scheduled Pluggy synchronization FAILED ({WarningCount} warning(s)/error(s)).",
                        result.WarningsAndErrors.Count);
                }
            }
            catch (SyncAlreadyRunningException ex)
            {
                logger.LogInformation("Skipping scheduled sync cycle: {Reason}", ex.Message);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Treat transient failures (including paused Supabase free project or upstream outage) as recoverable
                ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "scheduler"));
                logger.LogError(
                    ex,
                    "Scheduled Pluggy synchronization failed: {RedactedMessage}. Worker will retry on next cron window.",
                    SensitiveDataRedactor.Redact(ex.Message));
            }
        }
    }
}
