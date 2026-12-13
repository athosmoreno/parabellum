using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.IntegrationTests.Persistence;
using Parabellum.Infrastructure.Persistence;
using Parabellum.Infrastructure.Sync;
using Testcontainers.PostgreSql;
using Xunit;

namespace Parabellum.IntegrationTests.Sync;

public sealed class PostgresAdvisoryLockIntegrationTests
{
    [PostgresFact]
    [Trait("Category", "Integration")]
    public async Task TwoIndependentSyncServices_EnforcePostgresAdvisoryLockContention_AndReleaseCleanly()
    {
        var externalConnectionString = Environment.GetEnvironmentVariable("PARABELLUM_TEST_POSTGRES_CONNECTION_STRING");
        PostgreSqlContainer? container = null;
        string connectionString;

        if (!string.IsNullOrWhiteSpace(externalConnectionString))
        {
            connectionString = externalConnectionString;
        }
        else
        {
            container = new PostgreSqlBuilder("postgres:16-alpine").Build();
            await container.StartAsync();
            connectionString = container.GetConnectionString();
        }

        try
        {
            IDbContextFactory<ParabellumDbContext> factory = new PostgresDbContextFactory(connectionString);
            await using (var db = await factory.CreateDbContextAsync())
            {
                await db.Database.MigrateAsync();
            }

            var firstEnteredUpstream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var pluggy1 = new BlockingPluggyClient(
                onGetItemAsync: async ct =>
                {
                    firstEnteredUpstream.TrySetResult();
                    await releaseFirst.Task.WaitAsync(ct);
                });
            var pluggy2 = new BlockingPluggyClient();

            using var service1 = CreateService(factory, pluggy1);
            using var service2 = CreateService(factory, pluggy2);

            var run1Task = service1.SynchronizeAsync(new SyncRequest("schedule"));
            await firstEnteredUpstream.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // Second independent process/connection must fail fast with SyncAlreadyRunningException
            await Assert.ThrowsAsync<SyncAlreadyRunningException>(
                () => service2.SynchronizeAsync(new SyncRequest("cli")));

            releaseFirst.TrySetResult();
            var run1Result = await run1Task;
            Assert.Equal("succeeded", run1Result.Status);

            // Once connection 1 unlocks, connection 2 acquires the advisory lock and succeeds
            var run2Result = await service2.SynchronizeAsync(new SyncRequest("cli"));
            Assert.Equal("succeeded", run2Result.Status);
        }
        finally
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
    }

    private static EfCorePluggySyncService CreateService(
        IDbContextFactory<ParabellumDbContext> factory,
        IPluggyClient pluggyClient)
        => new(
            factory,
            pluggyClient,
            Options.Create(new PluggyOptions { ClientId = "id", ClientSecret = "secret", ItemIds = ["item-1"] }),
            Options.Create(new DatabaseOptions { ConnectionString = "Postgres" }),
            TimeProvider.System,
            NullLogger<EfCorePluggySyncService>.Instance);

    private sealed class PostgresDbContextFactory(string connectionString) : IDbContextFactory<ParabellumDbContext>
    {
        public ParabellumDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "public"))
                .Options;
            return new ParabellumDbContext(options);
        }
    }

    private sealed class BlockingPluggyClient(Func<CancellationToken, Task>? onGetItemAsync = null) : IPluggyClient
    {
        public async Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
        {
            if (onGetItemAsync is not null)
            {
                await onGetItemAsync(cancellationToken);
            }

            return new PluggyItemDto(itemId, "Banco", "UPDATED", "SUCCESS", DateTimeOffset.UtcNow, null, null, null);
        }

        public Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyAccountDto>>(
            [
                new PluggyAccountDto("acc-1", itemId, "BANK", "CHECKING_ACCOUNT", "Conta", null, "1111", 100m, "BRL", null)
            ]);

        public Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyBillDto>>([]);

        public Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(string accountId, DateOnly? fromDate, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>([]);
    }
}
