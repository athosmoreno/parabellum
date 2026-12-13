using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.Domain.Entities;
using Parabellum.Infrastructure.Persistence;
using Parabellum.Infrastructure.Sync;
using Xunit;

namespace Parabellum.IntegrationTests.Sync;

public sealed class SyncRobustnessTests
{
    [Fact]
    public async Task Sync_IsolatesDbContextPerItem_RepairsOrphanedRuns_AndFinalizesAsPartial()
    {
        var dbName = $"parabellum-robust-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        var timeProvider = new FixedTimeProvider(now);

        // Seed an orphaned running sync_run older than 2 hours
        await using (var seedDb = await factory.CreateDbContextAsync())
        {
            seedDb.SyncRuns.Add(new SyncRun
            {
                TriggerSource = "schedule",
                StartedAtUtc = now.AddHours(-5),
                Status = "running"
            });
            await seedDb.SaveChangesAsync();
        }

        var pluggy = new RobustnessPluggyClient
        {
            ThrowOnItem = "item-failing",
            AccountsByItem =
            {
                ["item-healthy"] = [new PluggyAccountDto("acc-ok", "item-healthy", "BANK", "CHECKING_ACCOUNT", "Conta OK", null, "1234", 1000m, "BRL", null)]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-failing", "item-healthy"], timeProvider);
        var result = await service.SynchronizeAsync(new SyncRequest("cli"));

        Assert.Equal("partial", result.Status);
        Assert.Equal(1, result.ItemsProcessed);
        Assert.Single(result.WarningsAndErrors);

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.DoesNotContain(await verifyDb.SyncRuns.ToListAsync(), r => r.Status == "running");
        Assert.Equal(1, await verifyDb.Accounts.CountAsync());
    }

    [Fact]
    public async Task Sync_SkipsUnhealthyItem_DeactivatesMissingAccounts_AndPreservesBalanceWhenNull()
    {
        var dbName = $"parabellum-unhealthy-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] =
                [
                    new PluggyAccountDto("acc-keep", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta 1", null, "1111", 2500m, "BRL", null),
                    new PluggyAccountDto("acc-drop", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta 2", null, "2222", 300m, "BRL", null)
                ]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(now));
        var first = await service.SynchronizeAsync(new SyncRequest("cli"));
        Assert.Equal("succeeded", first.Status);

        // Second run: acc-drop disappears and acc-keep returns null balance -> acc-drop becomes inactive, acc-keep keeps 2500m
        pluggy.AccountsByItem["item-1"] =
        [
            new PluggyAccountDto("acc-keep", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta 1", null, "1111", null, "BRL", null)
        ];

        var second = await service.SynchronizeAsync(new SyncRequest("cli"));
        Assert.Equal("partial", second.Status);

        DateTimeOffset? syncedBeforeError;
        await using (var db = await factory.CreateDbContextAsync())
        {
            var keep = await db.Accounts.SingleAsync(x => x.PluggyAccountId == "acc-keep");
            var drop = await db.Accounts.SingleAsync(x => x.PluggyAccountId == "acc-drop");
            Assert.Equal(2500m, keep.Balance);
            Assert.True(keep.IsActive);
            Assert.False(drop.IsActive);
            Assert.True(keep.InitialHistoryCompleted);

            syncedBeforeError = (await db.Connections.SingleAsync()).LastSyncedAtUtc;
        }

        // Third run: item enters LOGIN_ERROR -> must NOT advance LastSyncedAtUtc
        pluggy.StatusOverrideByItem["item-1"] = ("LOGIN_ERROR", "INVALID_CREDENTIALS");
        var third = await service.SynchronizeAsync(new SyncRequest("cli"));
        Assert.Equal("failed", third.Status);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var conn = await db.Connections.SingleAsync();
            Assert.Equal(syncedBeforeError, conn.LastSyncedAtUtc);
        }
    }

    [Fact]
    public async Task Sync_SaveChangesFailureOnFirstItem_DoesNotPoisonSecondItem()
    {
        var dbName = $"parabellum-savefail-{Guid.NewGuid():N}";
        var interceptor = new ThrowOnMatchingSaveInterceptor(
            shouldThrow: ctx => ctx.ChangeTracker.Entries<Account>().Any(e => e.Entity.PluggyAccountId == "acc-fail"));
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName, interceptor);

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] = [new PluggyAccountDto("acc-fail", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta Falha", null, "1111", 100m, "BRL", null)],
                ["item-2"] = [new PluggyAccountDto("acc-good", "item-2", "BANK", "CHECKING_ACCOUNT", "Conta Boa", null, "2222", 200m, "BRL", null)]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-1", "item-2"], new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero)));
        var result = await service.SynchronizeAsync(new SyncRequest("cli"));

        Assert.Equal("partial", result.Status);
        Assert.Equal(1, result.ItemsProcessed);
        Assert.Contains(result.WarningsAndErrors, w => w.Contains("DbUpdateException", StringComparison.Ordinal));

        await using var verifyDb = await factory.CreateDbContextAsync();
        Assert.DoesNotContain(await verifyDb.SyncRuns.ToListAsync(), r => r.Status == "running");
        var savedAccount = await verifyDb.Accounts.SingleAsync();
        Assert.Equal("acc-good", savedAccount.PluggyAccountId);
    }

    [Fact]
    public async Task Sync_ReconciliationFailure_FinalizesSyncRunAsPartial_NotRunningOrSucceeded()
    {
        var dbName = $"parabellum-reconcilefail-{Guid.NewGuid():N}";
        var interceptor = new ThrowOnMatchingSaveInterceptor(
            shouldThrow: ctx => ctx.ChangeTracker.Entries<Transaction>().Any(e => e.State == EntityState.Modified && e.Entity.PairedTransactionId != null));
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName, interceptor);

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] =
                [
                    new PluggyAccountDto("acc-a", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta A", null, "1111", 1000m, "BRL", null),
                    new PluggyAccountDto("acc-b", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta B", null, "2222", 1000m, "BRL", null)
                ]
            },
            TransactionsByAccount =
            {
                ["acc-a"] = [new PluggyTransactionDto("tx-out", "acc-a", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), "PIX ENVIADO", null, -500m, "BRL", "Transfer", "DEBIT", "POSTED", "PIX", null, null, null)],
                ["acc-b"] = [new PluggyTransactionDto("tx-in", "acc-b", new DateTimeOffset(2026, 12, 10, 12, 5, 0, TimeSpan.Zero), "PIX RECEBIDO", null, 500m, "BRL", "Transfer", "CREDIT", "POSTED", "PIX", null, null, null)]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero)));
        await Assert.ThrowsAsync<DbUpdateException>(() => service.SynchronizeAsync(new SyncRequest("cli")));

        await using var verifyDb = await factory.CreateDbContextAsync();
        var run = await verifyDb.SyncRuns.SingleAsync();
        Assert.Equal("partial", run.Status);
        Assert.NotNull(run.FinishedAtUtc);
        Assert.NotNull(run.ErrorsJson);
    }

    [Fact]
    public async Task Sync_CancellationMidRun_FinalizesSyncRunAsCancelled()
    {
        var dbName = $"parabellum-cancel-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        using var cts = new CancellationTokenSource();

        var pluggy = new RobustnessPluggyClient
        {
            OnGetItem = _ => cts.Cancel()
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SynchronizeAsync(new SyncRequest("cli"), cts.Token));

        await using var verifyDb = await factory.CreateDbContextAsync();
        var run = await verifyDb.SyncRuns.SingleAsync();
        Assert.Equal("cancelled", run.Status);
        Assert.NotNull(run.FinishedAtUtc);
    }

    [Fact]
    public async Task Sync_InterruptedInitialSync_DoesNotMarkInitialHistoryCompleted_AndSecondSyncCompletesFullHistory()
    {
        var dbName = $"parabellum-interrupted-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var failTransactions = true;

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] = [new PluggyAccountDto("acc-1", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta", null, "1111", 100m, "BRL", null)]
            },
            TransactionsByAccount =
            {
                ["acc-1"] = [new PluggyTransactionDto("tx-1", "acc-1", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), "COMPRA", null, -50m, "BRL", "Food", "DEBIT", "POSTED", null, "Loja", null, null)]
            },
            ThrowOnTransactionsPredicate = _ => failTransactions
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero)));
        var first = await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));
        Assert.Equal("failed", first.Status);

        await using (var db = await factory.CreateDbContextAsync())
        {
            var acc = await db.Accounts.SingleAsync();
            Assert.False(acc.InitialHistoryCompleted);
        }

        // Second sync without --full must still request full history (fromDate == null)
        failTransactions = false;
        var second = await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));
        Assert.Equal("succeeded", second.Status);
        Assert.Null(pluggy.LastFromDateRequested);

        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.True((await db.Accounts.SingleAsync()).InitialHistoryCompleted);
        }
    }

    [Fact]
    public async Task Sync_ExpiredConsent_AndEmptyAccounts_DoNotAdvanceLastSyncedAtUtc()
    {
        var dbName = $"parabellum-consent-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);

        var pluggy = new RobustnessPluggyClient
        {
            ConsentExpiresByItem = { ["item-expired"] = now.AddMinutes(-5) },
            AccountsByItem = { ["item-empty"] = [] }
        };

        using var service = CreateService(factory, pluggy, ["item-expired", "item-empty"], new FixedTimeProvider(now));
        var result = await service.SynchronizeAsync(new SyncRequest("cli"));

        Assert.Equal("failed", result.Status);
        Assert.Equal(0, result.ItemsProcessed);
        Assert.Contains(result.WarningsAndErrors, w => w.Contains("CONSENT_EXPIRED", StringComparison.Ordinal));
        Assert.Contains(result.WarningsAndErrors, w => w.Contains("zero accounts", StringComparison.OrdinalIgnoreCase));

        await using var db = await factory.CreateDbContextAsync();
        var connections = await db.Connections.ToListAsync();
        Assert.All(connections, c => Assert.Null(c.LastSyncedAtUtc));
    }

    [Fact]
    public async Task Sync_NullBillTotalAmount_StaysNullAndNotPaid_AndNullInitialAccountBalanceStaysNull()
    {
        var dbName = $"parabellum-nullmoney-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] = [new PluggyAccountDto("acc-card", "item-1", "CREDIT", "CREDIT_CARD", "Cartão", null, "9999", null, "BRL", null)]
            },
            BillsByAccount =
            {
                ["acc-card"] = [new PluggyBillDto("bill-null", new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 3), null, "BRL", null)]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(now));
        var result = await service.SynchronizeAsync(new SyncRequest("cli"));

        Assert.Equal("partial", result.Status);
        Assert.Contains(result.WarningsAndErrors, w => w.Contains("null balance", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.WarningsAndErrors, w => w.Contains("null totalAmount", StringComparison.OrdinalIgnoreCase));

        await using var db = await factory.CreateDbContextAsync();
        var account = await db.Accounts.SingleAsync();
        var bill = await db.Bills.SingleAsync();
        Assert.Null(account.Balance);
        Assert.Null(bill.TotalAmount);
        Assert.NotEqual("paid", bill.Status);
    }

    [Fact]
    public async Task Sync_PendingRotationDuplicateInBatch_AmbiguousTwins_UnknownMerchant_OutOfBatchBill_AndForeignCurrency()
    {
        var dbName = $"parabellum-dedup-edge-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);

        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] = [new PluggyAccountDto("acc-usd-card", "item-1", "CREDIT", "CREDIT_CARD", "Global Card", null, "4321", 500m, "USD", null)]
            },
            BillsByAccount =
            {
                ["acc-usd-card"] = [new PluggyBillDto("bill-1", new DateOnly(2026, 12, 25), new DateOnly(2026, 12, 18), 500m, "USD", 50m)]
            },
            TransactionsByAccount =
            {
                ["acc-usd-card"] =
                [
                    // Pending purchase that will rotate ID AND appear twice in next batch
                    new PluggyTransactionDto("tx-pend-1", "acc-usd-card", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), "COFFEE SHOP", null, 15m, "USD", "Food", "DEBIT", "PENDING", null, "Coffee Shop", null, new PluggyCreditCardMetadataDto(null, null, "bill-1", null)),
                    // Two twin pending purchases that must NOT collapse ambiguously
                    new PluggyTransactionDto("tx-twin-a", "acc-usd-card", new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.Zero), "UBER TRIP", null, 20m, "USD", "Transport", "DEBIT", "PENDING", null, "Uber", null, null),
                    new PluggyTransactionDto("tx-twin-b", "acc-usd-card", new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero), "UBER TRIP", null, 20m, "USD", "Transport", "DEBIT", "PENDING", null, "Uber", null, null),
                    // Unknown merchant pending must not loose-match
                    new PluggyTransactionDto("tx-unk-pend", "acc-usd-card", new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero), "---", null, 33m, "USD", null, "DEBIT", "PENDING", null, null, null, null)
                ]
            }
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(now));
        var first = await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: true));
        Assert.Equal("succeeded", first.Status);

        // Second sync:
        // - bills endpoint returns empty (bill-1 already in DB, out of batch!)
        // - tx-pend-1 rotates to tx-post-1 AND appears twice in the batch (duplicate payload)
        // - twin posted arrives, must create new row instead of collapsing ambiguous twins
        // - unknown merchant posted arrives with different description, must NOT loose-match tx-unk-pend
        // - foreign EUR tx with AmountInAccountCurrency on USD account must store USD, not EUR or BRL
        pluggy.BillsByAccount["acc-usd-card"] = [];
        pluggy.TransactionsByAccount["acc-usd-card"] =
        [
            new PluggyTransactionDto("tx-post-1", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), "COFFEE SHOP", null, 15m, "USD", "Food", "DEBIT", "POSTED", null, "Coffee Shop", null, new PluggyCreditCardMetadataDto(null, null, "bill-1", null)),
            new PluggyTransactionDto("tx-post-1", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), "COFFEE SHOP", null, 15m, "USD", "Food", "DEBIT", "POSTED", null, "Coffee Shop", null, new PluggyCreditCardMetadataDto(null, null, null, null)),
            new PluggyTransactionDto("tx-twin-posted", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 13, 0, 0, TimeSpan.Zero), "UBER TRIP", null, 20m, "USD", "Transport", "DEBIT", "POSTED", null, "Uber", null, null),
            new PluggyTransactionDto("tx-unk-posted", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero), "PADARIA", null, 33m, "USD", null, "DEBIT", "POSTED", null, "UNKNOWN", null, null),
            new PluggyTransactionDto("tx-fx-eur", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero), "PARIS CAFE", null, 108m, "EUR", "Food", "DEBIT", "POSTED", null, "Paris Cafe", null, null, IsAmountInAccountCurrency: true)
        ];

        var second = await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));
        Assert.Equal("succeeded", second.Status);

        await using var verifyDb = await factory.CreateDbContextAsync();
        var post1 = await verifyDb.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-post-1");
        // Second duplicate entry cleared BillId from bill-1 -> null, proving both duplicate handling and BillId clearing!
        Assert.Null(post1.BillId);

        // Out-of-batch bill lookup test: restore bill-1 link even when GetBills returns empty
        pluggy.TransactionsByAccount["acc-usd-card"] =
        [
            new PluggyTransactionDto("tx-post-1", "acc-usd-card", new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero), "COFFEE SHOP", null, 15m, "USD", "Food", "DEBIT", "POSTED", null, "Coffee Shop", null, new PluggyCreditCardMetadataDto(null, null, "bill-1", null))
        ];
        await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        await using var verifyDb2 = await factory.CreateDbContextAsync();
        var bill1 = await verifyDb2.Bills.SingleAsync(x => x.PluggyBillId == "bill-1");
        var post1Linked = await verifyDb2.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-post-1");
        Assert.Equal(bill1.Id, post1Linked.BillId);

        // Ambiguous twins stayed separate (tx-twin-a, tx-twin-b, tx-twin-posted all exist)
        Assert.True(await verifyDb2.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-twin-a"));
        Assert.True(await verifyDb2.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-twin-b"));
        Assert.True(await verifyDb2.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-twin-posted"));

        // Unknown merchant did not collapse tx-unk-pend
        Assert.True(await verifyDb2.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-unk-pend"));
        Assert.True(await verifyDb2.Transactions.AnyAsync(x => x.PluggyTransactionId == "tx-unk-posted"));

        // Foreign currency converted amount uses account currency ("USD"), not "EUR" or hardcoded "BRL"
        var fx = await verifyDb2.Transactions.SingleAsync(x => x.PluggyTransactionId == "tx-fx-eur");
        Assert.Equal("USD", fx.CurrencyCode);
    }

    [Fact]
    public async Task Sync_RetriggersFullHistory_WhenPreviousFullFetchHadPaginationWarning()
    {
        var dbName = $"parabellum-watermark-{Guid.NewGuid():N}";
        IDbContextFactory<ParabellumDbContext> factory = new InMemoryDbContextFactory(dbName);
        var pluggy = new RobustnessPluggyClient
        {
            AccountsByItem =
            {
                ["item-1"] = [new PluggyAccountDto("acc-1", "item-1", "BANK", "CHECKING_ACCOUNT", "Conta", null, "1111", 100m, "BRL", null)]
            },
            TransactionsByAccount =
            {
                ["acc-1"] =
                [
                    new PluggyTransactionDto("tx-1", "acc-1", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), "COMPRA", null, -50m, "BRL", "Food", "DEBIT", "POSTED", null, null, null, null)
                ]
            },
            TxWarningsToReturn = ["Repeated cursor detected during pagination."]
        };

        using var service = CreateService(factory, pluggy, ["item-1"], new FixedTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero)));
        await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        Assert.Null(pluggy.LastFromDateRequested);
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.False((await db.Accounts.SingleAsync()).InitialHistoryCompleted);
        }

        // Next incremental sync MUST still request full history (fromDate == null) because previous full fetch was truncated
        pluggy.TxWarningsToReturn = [];
        await service.SynchronizeAsync(new SyncRequest("cli", FullHistory: false));

        Assert.Null(pluggy.LastFromDateRequested);
        await using (var db = await factory.CreateDbContextAsync())
        {
            Assert.True((await db.Accounts.SingleAsync()).InitialHistoryCompleted);
        }
    }

    private static EfCorePluggySyncService CreateService(
        IDbContextFactory<ParabellumDbContext> factory,
        IPluggyClient pluggyClient,
        List<string> itemIds,
        TimeProvider timeProvider)
        => new(
            factory,
            pluggyClient,
            Options.Create(new PluggyOptions { ClientId = "id", ClientSecret = "secret", ItemIds = itemIds }),
            Options.Create(new DatabaseOptions { ConnectionString = "InMemory" }),
            timeProvider,
            NullLogger<EfCorePluggySyncService>.Instance);

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class InMemoryDbContextFactory(
        string databaseName,
        IInterceptor? interceptor = null) : IDbContextFactory<ParabellumDbContext>
    {
        public ParabellumDbContext CreateDbContext()
        {
            var builder = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseInMemoryDatabase(databaseName);
            if (interceptor is not null)
            {
                builder.AddInterceptors(interceptor);
            }

            return new ParabellumDbContext(builder.Options);
        }
    }

    private sealed class ThrowOnMatchingSaveInterceptor(Func<DbContext, bool> shouldThrow) : SaveChangesInterceptor
    {
        private bool _thrown;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_thrown && eventData.Context is not null && shouldThrow(eventData.Context))
            {
                _thrown = true;
                throw new DbUpdateException("Simulated SaveChanges failure");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RobustnessPluggyClient : IPluggyClient
    {
        public string? ThrowOnItem { get; init; }
        public Action<string>? OnGetItem { get; init; }
        public Func<string, bool>? ThrowOnTransactionsPredicate { get; set; }
        public Dictionary<string, (string Status, string ExecutionStatus)> StatusOverrideByItem { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, DateTimeOffset?> ConsentExpiresByItem { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<PluggyAccountDto>> AccountsByItem { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<PluggyBillDto>> BillsByAccount { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<PluggyTransactionDto>> TransactionsByAccount { get; } = new(StringComparer.Ordinal);
        public List<string> TxWarningsToReturn { get; set; } = [];
        public bool TxTruncatedToReturn { get; set; }
        public DateOnly? LastFromDateRequested { get; private set; }

        public Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
        {
            OnGetItem?.Invoke(itemId);
            cancellationToken.ThrowIfCancellationRequested();

            if (string.Equals(itemId, ThrowOnItem, StringComparison.Ordinal))
            {
                throw new HttpRequestException("Simulated upstream failure");
            }

            var (status, exec) = StatusOverrideByItem.TryGetValue(itemId, out var pair)
                ? pair
                : ("UPDATED", "SUCCESS");

            ConsentExpiresByItem.TryGetValue(itemId, out var consentExpires);

            return Task.FromResult(new PluggyItemDto(itemId, "Banco", status, exec, new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), consentExpires, null, null));
        }

        public Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(string itemId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyAccountDto>>(AccountsByItem.TryGetValue(itemId, out var list) ? list : []);

        public Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(string accountId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyBillDto>>(BillsByAccount.TryGetValue(accountId, out var list) ? list : []);

        public Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(string accountId, DateOnly? fromDate, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PluggyTransactionDto>>(TransactionsByAccount.TryGetValue(accountId, out var list) ? list : []);

        public Task<PluggyFetchResult<PluggyTransactionDto>> GetTransactionsWithWarningsAsync(
            string accountId,
            DateOnly? fromDate,
            CancellationToken cancellationToken = default)
        {
            if (ThrowOnTransactionsPredicate?.Invoke(accountId) == true)
            {
                throw new HttpRequestException("Simulated mid-sync transaction failure");
            }

            LastFromDateRequested = fromDate;
            var list = TransactionsByAccount.TryGetValue(accountId, out var found) ? found : [];
            var isTruncated = TxTruncatedToReturn || TxWarningsToReturn.Count > 0;
            return Task.FromResult(new PluggyFetchResult<PluggyTransactionDto>(list, TxWarningsToReturn, IsTruncated: isTruncated));
        }
    }
}
