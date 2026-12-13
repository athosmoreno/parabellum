using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Infrastructure.Scheduling;
using Xunit;

namespace Parabellum.UnitTests.Scheduling;

public sealed class PluggySyncBackgroundServiceTests
{
    [Fact]
    public async Task StartupCatchUp_RunsWhenLastGoodSyncIsOlderThanThreshold()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService();
        var historyReader = new StubHistoryReader(now.AddHours(-13));
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger, thresholdHours: 12);
        await service.RunStartupCatchUpIfNeededAsync(
            new PluggyOptions { EnableStartupCatchUp = true, StartupCatchUpThresholdHours = 12 },
            CancellationToken.None);

        var request = Assert.Single(syncService.Requests);
        Assert.Equal("startup_catchup", request.TriggerSource);
        Assert.False(request.FullHistory);
    }

    [Fact]
    public async Task StartupCatchUp_RunsWhenLastGoodSyncIsMissing()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService();
        var historyReader = new StubHistoryReader(lastGoodUtc: null);
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger, thresholdHours: 12);
        await service.RunStartupCatchUpIfNeededAsync(
            new PluggyOptions { EnableStartupCatchUp = true, StartupCatchUpThresholdHours = 12 },
            CancellationToken.None);

        var request = Assert.Single(syncService.Requests);
        Assert.Equal("startup_catchup", request.TriggerSource);
    }

    [Fact]
    public async Task StartupCatchUp_RunsAtThresholdBoundary()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService();
        var historyReader = new StubHistoryReader(now.AddHours(-12));
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger, thresholdHours: 12);
        await service.RunStartupCatchUpIfNeededAsync(
            new PluggyOptions { EnableStartupCatchUp = true, StartupCatchUpThresholdHours = 12 },
            CancellationToken.None);

        var request = Assert.Single(syncService.Requests);
        Assert.Equal("startup_catchup", request.TriggerSource);
    }

    [Fact]
    public async Task StartupCatchUp_SkipsWhenLastGoodSyncIsRecent()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService();
        var historyReader = new StubHistoryReader(now.AddHours(-3));
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger, thresholdHours: 12);
        await service.RunStartupCatchUpIfNeededAsync(
            new PluggyOptions { EnableStartupCatchUp = true, StartupCatchUpThresholdHours = 12 },
            CancellationToken.None);

        Assert.Empty(syncService.Requests);
    }

    [Fact]
    public async Task ExecuteSyncCycle_LogsErrorWithRedactedDetails_WhenResultIsPartial()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService(
            statusToReturn: "partial",
            warnings: ["Item ****1234 failed for CPF 12345678901"]);
        var historyReader = new StubHistoryReader(now);
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger);
        await service.ExecuteSyncCycleAsync("schedule", CancellationToken.None);

        var errorLog = Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("PARTIAL", errorLog.Message, StringComparison.Ordinal);
        Assert.Contains("[REDACTED-CPF]", errorLog.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("12345678901", errorLog.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteSyncCycle_SkipsGracefully_WhenSyncAlreadyRunning()
    {
        var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
        var syncService = new SpySyncService(exceptionToThrow: new SyncAlreadyRunningException("locked"));
        var historyReader = new StubHistoryReader(now);
        var logger = new CapturingLogger<PluggySyncBackgroundService>();

        var service = CreateScheduler(syncService, historyReader, now, logger);
        await service.ExecuteSyncCycleAsync("schedule", CancellationToken.None);

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("Skipping", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WorkerHeartbeatService_WritesUtcTimestampToConfiguredPath()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"parabellum-hb-{Guid.NewGuid():N}");
        try
        {
            var fixedNow = new DateTimeOffset(2026, 12, 13, 20, 0, 0, TimeSpan.Zero);
            var heartbeat = new WorkerHeartbeatService(
                new FixedTimeProvider(fixedNow),
                new CapturingLogger<WorkerHeartbeatService>(),
                tempFile);

            await heartbeat.WriteHeartbeatAsync(CancellationToken.None);

            Assert.True(File.Exists(tempFile));
            var content = await File.ReadAllTextAsync(tempFile);
            Assert.Equal("2026-12-13T20:00:00.0000000+00:00", content);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    private static PluggySyncBackgroundService CreateScheduler(
        IPluggySyncService syncService,
        ISyncRunHistoryReader historyReader,
        DateTimeOffset nowUtc,
        ILogger<PluggySyncBackgroundService> logger,
        int thresholdHours = 12)
        => new(
            syncService,
            historyReader,
            Options.Create(new PluggyOptions
            {
                ClientId = "id",
                ClientSecret = "secret",
                ItemIds = ["item-1"],
                EnableStartupCatchUp = true,
                StartupCatchUpThresholdHours = thresholdHours
            }),
            Options.Create(new TelemetryOptions()),
            new FixedTimeProvider(nowUtc),
            logger);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHistoryReader(DateTimeOffset? lastGoodUtc) : ISyncRunHistoryReader
    {
        public Task<DateTimeOffset?> GetLastGoodSyncFinishedAtUtcAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(lastGoodUtc);
    }

    private sealed class SpySyncService(
        string statusToReturn = "succeeded",
        IReadOnlyList<string>? warnings = null,
        Exception? exceptionToThrow = null) : IPluggySyncService
    {
        public List<SyncRequest> Requests { get; } = [];

        public Task<SyncExecutionResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            if (exceptionToThrow is not null)
            {
                throw exceptionToThrow;
            }

            var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new SyncExecutionResult(
                Guid.NewGuid(),
                statusToReturn,
                now.AddSeconds(-1),
                now,
                1,
                1,
                0,
                0,
                0,
                0,
                warnings ?? []));
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
