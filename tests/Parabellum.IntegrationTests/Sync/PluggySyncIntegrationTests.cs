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

public sealed class PluggySyncIntegrationTests
{
    [Fact]
    public async Task SynchronizeAsync_IsIdempotent_PromotesPendingTransactionsWithNewIds_PreservesManualNotionCategory_AndPairsInternalTransfers()
    {
        var dbName = $"parabellum-sync-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var fakePluggy = new MutableFakePluggyClient();

        var pluggyOptions = Options.Create(new PluggyOptions
        {
            ClientId = "client-id",
            ClientSecret = "client-secret",
            ItemIds = ["item-bank-a", "item-bank-b"],
            IncrementalLookbackDays = 45
        });

        var dbOptions = Options.Create(new DatabaseOptions
        {
            ConnectionString = "InMemory",
            SyncRunRetentionDays = 90
        });

        using var syncService = new EfCorePluggySyncService(
            factory,
            fakePluggy,
            pluggyOptions,
            dbOptions,
            TimeProvider.System,
            NullLogger<EfCorePluggySyncService>.Instance);

        // 1. Initial sync imports connections, accounts, bills, transactions, and pairs cross-bank internal transfer
        var firstRun = await syncService.SynchronizeAsync(new SyncRequest("cli", FullHistory: true));

        Assert.Equal("succeeded", firstRun.Status);
        Assert.Equal(2, firstRun.ItemsProcessed);
        Assert.Equal(3, firstRun.AccountsProcessed);
        Assert.Equal(1, firstRun.BillsCreated);
        Assert.Equal(5, firstRun.TransactionsCreated);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var transferLegs = await db.Transactions
                .Where(x => x.FlowType == "internal_transfer")
                .ToListAsync();
            Assert.Equal(2, transferLegs.Count);

            // Simulate user editing a category manually in Notion and linking a Notion page ID
            var pendingPurchase = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-pending-coffee-1");
            Assert.Equal("pending", pendingPurchase.Status);
            Assert.Equal(-34.50m, pendingPurchase.SignedAmount);

            pendingPurchase.FinalCategoryName = "Cafés e Lanches";
            pendingPurchase.CategorySource = "manual_notion";
            pendingPurchase.NotionPageId = "notion-page-coffee-123";
            await db.SaveChangesAsync();
        }

        // 2. Second sync over identical payloads creates 0 duplicates and performs 0 redundant updates
        var secondRun = await syncService.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        Assert.Equal("succeeded", secondRun.Status);
        Assert.Equal(0, secondRun.BillsCreated);
        Assert.Equal(0, secondRun.TransactionsCreated);
        Assert.Equal(0, secondRun.TransactionsUpdated);

        // 3. Bank settles pending transaction one day later AND rotates its Pluggy transaction ID
        fakePluggy.SettlePendingCardTransactionWithRotatedId("tx-settled-coffee-999");

        var thirdRun = await syncService.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        Assert.Equal("succeeded", thirdRun.Status);
        Assert.Equal(0, thirdRun.TransactionsCreated);
        Assert.Equal(1, thirdRun.TransactionsUpdated);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.Equal(5, await db.Transactions.CountAsync());

            var promoted = await db.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-settled-coffee-999");
            Assert.Equal("posted", promoted.Status);
            Assert.Equal("Cafés e Lanches", promoted.FinalCategoryName);
            Assert.Equal("manual_notion", promoted.CategorySource);
            Assert.Equal("notion-page-coffee-123", promoted.NotionPageId);
        }
    }

    private sealed class InMemoryDbContextFactory(string databaseName) : IDbContextFactory<ParabellumDbContext>
    {
        public ParabellumDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseInMemoryDatabase(databaseName)
                .Options;
            return new ParabellumDbContext(options);
        }
    }

    private sealed class MutableFakePluggyClient : IPluggyClient
    {
        private string _coffeeTxId = "tx-pending-coffee-1";
        private string _coffeeStatus = "PENDING";
        private DateTimeOffset _coffeeDate = new(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

        public void SettlePendingCardTransactionWithRotatedId(string newPluggyTransactionId)
        {
            _coffeeTxId = newPluggyTransactionId;
            _coffeeStatus = "POSTED";
            _coffeeDate = new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);
        }

        public Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
        {
            var name = itemId == "item-bank-a" ? "Nubank (MeuPluggy)" : "Itaú (MeuPluggy)";
            return Task.FromResult(new PluggyItemDto(
                Id: itemId,
                ConnectorName: name,
                Status: "UPDATED",
                ExecutionStatus: "SUCCESS",
                LastUpdatedAt: new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero),
                ConsentExpiresAt: new DateTimeOffset(2027, 10, 1, 0, 0, 0, TimeSpan.Zero),
                ErrorCode: null,
                ErrorMessage: null));
        }

        public Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(string itemId, CancellationToken cancellationToken = default)
        {
            if (itemId == "item-bank-a")
            {
                return Task.FromResult<IReadOnlyList<PluggyAccountDto>>(
                [
                    new PluggyAccountDto("acc-a-chk", itemId, "BANK", "CHECKING_ACCOUNT", "Conta Nu", null, "1111", 3200m, "BRL", null),
                    new PluggyAccountDto(
                        "acc-a-card",
                        itemId,
                        "CREDIT",
                        "CREDIT_CARD",
                        "Cartão Nu",
                        null,
                        "8670",
                        450m,
                        "BRL",
                        new PluggyCreditDataDto(15000m, 14550m, new DateOnly(2026, 12, 20), new DateOnly(2026, 12, 27), 50m, "MASTERCARD", "BLACK", "ACTIVE"))
                ]);
            }

            return Task.FromResult<IReadOnlyList<PluggyAccountDto>>(
            [
                new PluggyAccountDto("acc-b-chk", itemId, "BANK", "CHECKING_ACCOUNT", "Conta Itaú", null, "2222", 5000m, "BRL", null)
            ]);
        }

        public Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(string accountId, CancellationToken cancellationToken = default)
        {
            if (accountId != "acc-a-card")
            {
                return Task.FromResult<IReadOnlyList<PluggyBillDto>>([]);
            }

            return Task.FromResult<IReadOnlyList<PluggyBillDto>>(
            [
                new PluggyBillDto("bill-dec-2026", new DateOnly(2026, 12, 27), new DateOnly(2026, 12, 20), 450m, "BRL", 67.50m)
            ]);
        }

        public Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(
            string accountId,
            DateOnly? fromDate,
            CancellationToken cancellationToken = default)
        {
            return accountId switch
            {
                "acc-a-chk" => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>(
                [
                    new PluggyTransactionDto(
                        "tx-a-salary",
                        accountId,
                        new DateTimeOffset(2026, 12, 5, 14, 0, 0, TimeSpan.Zero),
                        "SALARIO DEZEMBRO",
                        null,
                        10000m,
                        "BRL",
                        "Salary",
                        "CREDIT",
                        "POSTED",
                        null,
                        null,
                        null,
                        null),
                    new PluggyTransactionDto(
                        "tx-a-pix-self-out",
                        accountId,
                        new DateTimeOffset(2026, 12, 9, 16, 0, 0, TimeSpan.Zero),
                        "PIX ENVIADO MESMA TITULARIDADE",
                        null,
                        -800m,
                        "BRL",
                        "Transfer",
                        "DEBIT",
                        "POSTED",
                        null,
                        null,
                        null,
                        null)
                ]),
                "acc-b-chk" => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>(
                [
                    new PluggyTransactionDto(
                        "tx-b-pix-self-in",
                        accountId,
                        new DateTimeOffset(2026, 12, 9, 16, 2, 0, TimeSpan.Zero),
                        "PIX RECEBIDO",
                        null,
                        800m,
                        "BRL",
                        "Transfer",
                        "CREDIT",
                        "POSTED",
                        null,
                        null,
                        null,
                        null)
                ]),
                "acc-a-card" => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>(
                [
                    new PluggyTransactionDto(
                        _coffeeTxId,
                        accountId,
                        _coffeeDate,
                        "CAFETERIA ESPECIAL",
                        null,
                        34.50m,
                        "BRL",
                        "Eating out",
                        "DEBIT",
                        _coffeeStatus,
                        null,
                        "Cafeteria Especial",
                        null,
                        new PluggyCreditCardMetadataDto(null, null, "bill-dec-2026", null)),
                    new PluggyTransactionDto(
                        "tx-card-book",
                        accountId,
                        new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero),
                        "LIVRARIA CULTURA 01/03",
                        null,
                        120m,
                        "BRL",
                        "Books",
                        "DEBIT",
                        "POSTED",
                        null,
                        "Livraria Cultura",
                        null,
                        new PluggyCreditCardMetadataDto(1, 3, "bill-dec-2026", null))
                ]),
                _ => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>([])
            };
        }
    }
}
