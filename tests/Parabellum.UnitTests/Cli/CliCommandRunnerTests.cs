using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Host.Cli;
using Parabellum.Infrastructure;
using Xunit;

namespace Parabellum.UnitTests.Cli;

public sealed class CliCommandRunnerTests
{
    [Fact]
    public async Task ConfigValidate_ReturnsError_WhenMoreThanFiveMeuPluggyItemsConfigured()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<DatabaseOptions>>(Options.Create(new DatabaseOptions
        {
            ConnectionString = "Host=localhost;Database=parabellum"
        }));
        services.AddSingleton<IOptions<PluggyOptions>>(Options.Create(new PluggyOptions
        {
            ClientId = "id",
            ClientSecret = "secret",
            ItemIdsCsv = "item-1,item-2,item-3,item-4,item-5,item-6"
        }));
        services.AddSingleton<IOptions<TelemetryOptions>>(Options.Create(new TelemetryOptions()));

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(["config", "validate"], stdout, stderr);

        Assert.Equal(CliExitCodes.InvalidArgumentsOrConfiguration, exitCode);
        Assert.Contains("5", stderr.ToString());
    }

    [Fact]
    public async Task SyncCommand_InvokesSyncServiceWithFullFlag_AndFormatsPortugueseReport()
    {
        var fakeSync = new FakeSyncService();
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<DatabaseOptions>>(Options.Create(new DatabaseOptions
        {
            ConnectionString = "Host=localhost;Database=parabellum",
            AutoMigrateOnStartup = false
        }));
        services.AddSingleton<IOptions<PluggyOptions>>(Options.Create(new PluggyOptions()));
        services.AddSingleton<IOptions<TelemetryOptions>>(Options.Create(new TelemetryOptions()));
        services.AddSingleton<IPluggySyncService>(fakeSync);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(["sync", "--full"], stdout, stderr);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.True(fakeSync.LastRequest?.FullHistory);
        Assert.Contains("Sincronização Pluggy Concluída", stdout.ToString());
    }

    [Fact]
    public async Task SyncCommand_ReturnsPartialExitCode_WhenSyncReportsPartial()
    {
        var fakeSync = new FakeSyncService(statusToReturn: "partial");
        var services = BuildCliServices(fakeSync);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(["sync"], stdout, stderr);
        Assert.Equal(CliExitCodes.PartialSuccess, exitCode);
    }

    [Fact]
    public async Task SyncCommand_ReturnsLockContendedExitCode_WhenSyncAlreadyRunning()
    {
        var fakeSync = new FakeSyncService(exceptionToThrow: new SyncAlreadyRunningException("locked"));
        var services = BuildCliServices(fakeSync);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(["sync"], stdout, stderr);
        Assert.Equal(CliExitCodes.LockContended, exitCode);
    }

    [Fact]
    public async Task SyncCommand_ReturnsRuntimeError_OnInvalidOperationException()
    {
        var fakeSync = new FakeSyncService(exceptionToThrow: new InvalidOperationException("upstream broke"));
        var services = BuildCliServices(fakeSync);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(["sync"], stdout, stderr);
        Assert.Equal(CliExitCodes.RuntimeError, exitCode);
    }

    [Fact]
    public async Task SyncCommand_HonorsNoMigrateFlag_AgainstAutoMigrateOnStartup()
    {
        var migrator = new SpyMigrationRunner();
        var services = BuildCliServices(new FakeSyncService(), autoMigrateOnStartup: true, migrator: migrator);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.Equal(CliExitCodes.Success, await runner.ExecuteAsync(["sync", "--no-migrate"], stdout, stderr));
        Assert.Equal(0, migrator.Calls);

        Assert.Equal(CliExitCodes.Success, await runner.ExecuteAsync(["sync"], stdout, stderr));
        Assert.Equal(1, migrator.Calls);
    }

    private static ServiceCollection BuildCliServices(
        IPluggySyncService syncService,
        bool autoMigrateOnStartup = false,
        IDatabaseMigrationRunner? migrator = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<DatabaseOptions>>(Options.Create(new DatabaseOptions
        {
            ConnectionString = "Host=localhost;Database=parabellum",
            AutoMigrateOnStartup = autoMigrateOnStartup
        }));
        services.AddSingleton<IOptions<PluggyOptions>>(Options.Create(new PluggyOptions()));
        services.AddSingleton<IOptions<TelemetryOptions>>(Options.Create(new TelemetryOptions()));
        services.AddSingleton(syncService);
        if (migrator is not null)
        {
            services.AddSingleton(migrator);
        }

        return services;
    }

    private sealed class SpyMigrationRunner : IDatabaseMigrationRunner
    {
        public int Calls { get; private set; }

        public Task MigrateAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSyncService(string statusToReturn = "succeeded", Exception? exceptionToThrow = null) : IPluggySyncService
    {
        public SyncRequest? LastRequest { get; private set; }

        public Task<SyncExecutionResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (exceptionToThrow is not null)
            {
                throw exceptionToThrow;
            }

            var now = new DateTimeOffset(2026, 12, 12, 23, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new SyncExecutionResult(
                SyncRunId: Guid.NewGuid(),
                Status: statusToReturn,
                StartedAtUtc: now.AddSeconds(-2),
                FinishedAtUtc: now,
                ItemsProcessed: 1,
                AccountsProcessed: 2,
                BillsCreated: 1,
                BillsUpdated: 0,
                TransactionsCreated: 5,
                TransactionsUpdated: 0,
                WarningsAndErrors: statusToReturn == "partial" ? ["Sample warning"] : []));
        }
    }
}
