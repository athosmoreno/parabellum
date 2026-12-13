using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.Infrastructure.Persistence;
using Parabellum.Infrastructure.Sync;
using Xunit;

namespace Parabellum.IntegrationTests.Sync;

public sealed class FinancialCorrectnessTests
{
    [Fact]
    public async Task TransferPairing_DoesNotFalsePositiveSalaryAndRent_PairsLegitimateTransfers_AndUnpairsOnAmountChange()
    {
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory($"parabellum-transfers-{Guid.NewGuid():N}");
        var fakePluggy = new ScenarioPluggyClient
        {
            Items = ["item-a", "item-b"],
            AccountsByItem =
            {
                ["item-a"] = [new PluggyAccountDto("acc-a", "item-a", "BANK", "CHECKING_ACCOUNT", "Conta A", null, "1111", 5000m, "BRL", null)],
                ["item-b"] = [new PluggyAccountDto("acc-b", "item-b", "BANK", "CHECKING_ACCOUNT", "Conta B", null, "2222", 5000m, "BRL", null)]
            },
            TransactionsByAccount =
            {
                ["acc-a"] =
                [
                    // False positive scenario: rent paid out matches salary received on another bank on the same day
                    new PluggyTransactionDto("tx-rent", "acc-a", new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero), "ALUGUEL APARTAMENTO", null, -3500m, "BRL", "Housing", "DEBIT", "POSTED", null, "Imobiliaria", null, null),
                    // Legitimate transfer out
                    new PluggyTransactionDto("tx-self-out", "acc-a", new DateTimeOffset(2026, 12, 8, 14, 0, 0, TimeSpan.Zero), "PIX ENVIADO CONTA PROPRIA", null, -800m, "BRL", "Transfer", "DEBIT", "POSTED", "PIX", null, null, null)
                ],
                ["acc-b"] =
                [
                    new PluggyTransactionDto("tx-salary", "acc-b", new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero), "SALARIO MENSAL", null, 3500m, "BRL", "Salary", "CREDIT", "POSTED", null, "Empresa LTDA", null, null),
                    // Legitimate transfer in
                    new PluggyTransactionDto("tx-self-in", "acc-b", new DateTimeOffset(2026, 12, 8, 14, 5, 0, TimeSpan.Zero), "PIX RECEBIDO", null, 800m, "BRL", "Transfer", "CREDIT", "POSTED", "PIX", null, null, null)
                ]
            }
        };

        using var sync = CreateSyncService(factory, fakePluggy, pendingExpirationDays: 10);
        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: true));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var rent = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-rent");
            var salary = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-salary");
            Assert.Equal("expense", rent.FlowType);
            Assert.Equal("income", salary.FlowType);
            Assert.Null(rent.PairedTransactionId);
            Assert.Null(salary.PairedTransactionId);

            var selfOut = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-self-out");
            var selfIn = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-self-in");
            Assert.Equal("internal_transfer", selfOut.FlowType);
            Assert.Equal("internal_transfer", selfIn.FlowType);
            Assert.Equal(selfIn.Id, selfOut.PairedTransactionId);
            Assert.Equal(selfOut.Id, selfIn.PairedTransactionId);
        }

        // Now change the incoming transfer amount so the pair is no longer valid -> must unpair both legs
        fakePluggy.TransactionsByAccount["acc-b"] =
        [
            new PluggyTransactionDto("tx-salary", "acc-b", new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero), "SALARIO MENSAL", null, 3500m, "BRL", "Salary", "CREDIT", "POSTED", null, "Empresa LTDA", null, null),
            new PluggyTransactionDto("tx-self-in", "acc-b", new DateTimeOffset(2026, 12, 8, 14, 5, 0, TimeSpan.Zero), "PIX RECEBIDO", null, 790m, "BRL", "Transfer", "CREDIT", "POSTED", "PIX", null, null, null)
        ];

        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var selfOut = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-self-out");
            var selfIn = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-self-in");
            Assert.Equal("expense", selfOut.FlowType);
            Assert.Equal("income", selfIn.FlowType);
            Assert.Null(selfOut.PairedTransactionId);
            Assert.Null(selfIn.PairedTransactionId);
        }
    }

    [Fact]
    public async Task PendingExpiration_RemovesCancelledStalePending_AndKeepsRecentPending()
    {
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory($"parabellum-pending-{Guid.NewGuid():N}");
        var fakeTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var fakePluggy = new ScenarioPluggyClient
        {
            Items = ["item-card"],
            AccountsByItem =
            {
                ["item-card"] = [new PluggyAccountDto("acc-card", "item-card", "CREDIT", "CREDIT_CARD", "Cartão", null, "8670", 500m, "BRL", null)]
            },
            TransactionsByAccount =
            {
                ["acc-card"] =
                [
                    new PluggyTransactionDto("tx-old-pending", "acc-card", new DateTimeOffset(2026, 11, 25, 15, 0, 0, TimeSpan.Zero), "CANCELLED ORDER", null, 200m, "BRL", "Shopping", "DEBIT", "PENDING", null, "Store", null, null),
                    new PluggyTransactionDto("tx-recent-pending", "acc-card", new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero), "RECENT ORDER", null, 150m, "BRL", "Shopping", "DEBIT", "PENDING", null, "Store", null, null)
                ]
            }
        };

        using var sync = CreateSyncService(factory, fakePluggy, pendingExpirationDays: 10, timeProvider: fakeTime);
        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: true));

        // On next sync, both vanished from Pluggy batch: old one (>= 10 days old) expires, recent one stays.
        fakePluggy.TransactionsByAccount["acc-card"] =
        [
            new PluggyTransactionDto("tx-posted-anchor", "acc-card", new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero), "PADARIA", null, 25m, "BRL", "Food", "DEBIT", "POSTED", null, "Padaria", null, null)
        ];

        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        await using var db = await factory.CreateDbContextAsync();
        Assert.False(await db.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-old-pending"));
        Assert.True(await db.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-recent-pending"));
    }

    [Fact]
    public async Task BillPaymentAllocation_DoesNotCountSamePaymentForTwoBills_AndRevertsPaidIfPaymentIsRemoved()
    {
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory($"parabellum-bills-{Guid.NewGuid():N}");
        var fakeTime = new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var fakePluggy = new ScenarioPluggyClient
        {
            Items = ["item-card"],
            AccountsByItem =
            {
                ["item-card"] =
                [
                    new PluggyAccountDto(
                        "acc-card",
                        "item-card",
                        "CREDIT",
                        "CREDIT_CARD",
                        "Cartão",
                        null,
                        "8670",
                        1000m,
                        "BRL",
                        new PluggyCreditDataDto(10000m, 9000m, new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 10), 150m, "VISA", "INFINITE", "ACTIVE"))
                ]
            },
            BillsByAccount =
            {
                ["acc-card"] =
                [
                    new PluggyBillDto("bill-nov", new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 5), 1000m, "BRL", 150m),
                    new PluggyBillDto("bill-dec", new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 5), 1000m, "BRL", 150m)
                ]
            },
            TransactionsByAccount =
            {
                ["acc-card"] =
                [
                    // Single payment of 1000 covers bill-nov only; bill-dec must stay overdue!
                    new PluggyTransactionDto("tx-pay-1", "acc-card", new DateTimeOffset(2026, 11, 9, 15, 0, 0, TimeSpan.Zero), "PAGAMENTO RECEBIDO", null, -1000m, "BRL", "Credit card payment", "CREDIT", "POSTED", null, null, null, null)
                ]
            }
        };

        using var sync = CreateSyncService(factory, fakePluggy, pendingExpirationDays: 10, timeProvider: fakeTime);
        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: true));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var nov = await db.Bills.SingleAsync(x => x.PluggyBillId == "bill-nov");
            var dec = await db.Bills.SingleAsync(x => x.PluggyBillId == "bill-dec");
            Assert.Equal("paid", nov.Status);
            Assert.Equal("overdue", dec.Status);
        }

        // Now add payment for December bill -> both paid
        fakePluggy.TransactionsByAccount["acc-card"].Add(
            new PluggyTransactionDto("tx-pay-2", "acc-card", new DateTimeOffset(2026, 12, 9, 15, 0, 0, TimeSpan.Zero), "PAGAMENTO RECEBIDO", null, -1000m, "BRL", "Credit card payment", "CREDIT", "POSTED", null, null, null, null));
        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var dec = await db.Bills.SingleAsync(x => x.PluggyBillId == "bill-dec");
            Assert.Equal("paid", dec.Status);
        }

        // Simulate payment reversal/removal -> bill-dec reverts from paid back to overdue
        await using (var db = await factory.CreateDbContextAsync())
        {
            var pay2 = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-pay-2");
            db.Transactions.Remove(pay2);
            await db.SaveChangesAsync();
        }

        fakePluggy.TransactionsByAccount["acc-card"].RemoveAll(x => x.Id == "tx-pay-2");
        await sync.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        await using (var db = await factory.CreateDbContextAsync())
        {
            var dec = await db.Bills.SingleAsync(x => x.PluggyBillId == "bill-dec");
            Assert.Equal("overdue", dec.Status);
        }
    }

    private static EfCorePluggySyncService CreateSyncService(
        IDbContextFactory<ParabellumDbContext> factory,
        IPluggyClient pluggyClient,
        int pendingExpirationDays,
        TimeProvider? timeProvider = null)
    {
        return new EfCorePluggySyncService(
            factory,
            pluggyClient,
            Options.Create(new PluggyOptions
            {
                ClientId = "id",
                ClientSecret = "secret",
                ItemIds = pluggyClient is ScenarioPluggyClient s ? s.Items : ["item-a", "item-b"],
                PendingExpirationDays = pendingExpirationDays
            }),
            Options.Create(new DatabaseOptions { ConnectionString = "InMemory" }),
            timeProvider ?? TimeProvider.System,
            NullLogger<EfCorePluggySyncService>.Instance);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class InMemoryDbContextFactory(string databaseName) : IDbContextFactory<ParabellumDbContext>
    {
        public ParabellumDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ParabellumDbContext>().UseInMemoryDatabase(databaseName).Options);
    }

    private sealed class ScenarioPluggyClient : IPluggyClient
    {
        public List<string> Items { get; init; } = [];
        public Dictionary<string, List<PluggyAccountDto>> AccountsByItem { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<PluggyBillDto>> BillsByAccount { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<PluggyTransactionDto>> TransactionsByAccount { get; } = new(StringComparer.Ordinal);

        public Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult(new PluggyItemDto(itemId, "Banco", "UPDATED", "SUCCESS", new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), null, null, null));

        public Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyAccountDto>>(AccountsByItem.TryGetValue(itemId, out var list) ? list : []);

        public Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyBillDto>>(BillsByAccount.TryGetValue(accountId, out var list) ? list : []);

        public Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(string accountId, DateOnly? fromDate, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>(TransactionsByAccount.TryGetValue(accountId, out var list) ? list : []);
    }
}
