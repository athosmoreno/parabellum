using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Sync;
using Parabellum.Host.Cli;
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

    private sealed class FakeSyncService : IPluggySyncService
    {
        public SyncRequest? LastRequest { get; private set; }

        public Task<SyncExecutionResult> SynchronizeAsync(SyncRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            var now = new DateTimeOffset(2026, 12, 12, 23, 0, 0, TimeSpan.Zero);
            return Task.FromResult(new SyncExecutionResult(
                SyncRunId: Guid.NewGuid(),
                Status: "succeeded",
                StartedAtUtc: now.AddSeconds(-2),
                FinishedAtUtc: now,
                ItemsProcessed: 1,
                AccountsProcessed: 2,
                BillsCreated: 1,
                BillsUpdated: 0,
                TransactionsCreated: 5,
                TransactionsUpdated: 0,
                WarningsAndErrors: []));
        }
    }
}
