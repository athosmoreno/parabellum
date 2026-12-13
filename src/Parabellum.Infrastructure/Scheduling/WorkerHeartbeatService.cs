using System.Globalization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Parabellum.Infrastructure.Scheduling;

public sealed class WorkerHeartbeatService(
    TimeProvider timeProvider,
    ILogger<WorkerHeartbeatService> logger,
    string? heartbeatFilePath = null) : BackgroundService
{
    private static readonly TimeSpan BeatInterval = TimeSpan.FromSeconds(30);
    private readonly string _heartbeatFilePath = string.IsNullOrWhiteSpace(heartbeatFilePath)
        ? ResolveDefaultPath()
        : heartbeatFilePath;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WriteHeartbeatAsync(stoppingToken).ConfigureAwait(false);

        using var timer = new PeriodicTimer(BeatInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await WriteHeartbeatAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task WriteHeartbeatAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dir = Path.GetDirectoryName(_heartbeatFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var timestamp = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
            await File.WriteAllTextAsync(_heartbeatFilePath, timestamp, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to update worker heartbeat file.");
        }
    }

    private static string ResolveDefaultPath()
        => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
            ? "/tmp/parabellum-heartbeat"
            : Path.Combine(Path.GetTempPath(), "parabellum-heartbeat");
}
