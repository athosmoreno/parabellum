using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Parabellum.Application.Configuration;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.Domain.Entities;
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;
using Parabellum.Infrastructure.Persistence;

namespace Parabellum.Infrastructure.Sync;

public sealed class EfCorePluggySyncService(
    IDbContextFactory<ParabellumDbContext> dbContextFactory,
    IPluggyClient pluggyClient,
    IOptions<PluggyOptions> pluggyOptions,
    IOptions<DatabaseOptions> databaseOptions,
    TimeProvider timeProvider,
    ILogger<EfCorePluggySyncService> logger) : IPluggySyncService, IDisposable
{
    private static readonly TimeSpan OrphanRunThreshold = TimeSpan.FromHours(2);
    private static readonly string[] OrphanedRunErrors = ["Orphaned running execution repaired on subsequent sync start."];
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public async Task<SyncExecutionResult> SynchronizeAsync(
        SyncRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = pluggyOptions.Value;
        var itemIds = options.GetDistinctItemIds();
        ValidateConfiguration(options, itemIds);

        if (!await _syncLock.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            throw new SyncAlreadyRunningException("Another synchronization run is already in progress in this process.");
        }

        try
        {
            await using var distributedLock = await PostgresSyncAdvisoryLock
                .TryAcquireAsync(dbContextFactory, cancellationToken)
                .ConfigureAwait(false);

            if (!distributedLock.Acquired)
            {
                throw new SyncAlreadyRunningException("Another synchronization run holds the PostgreSQL advisory lock.");
            }

            return await ExecuteSynchronizeLockedAsync(request, options, itemIds, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<SyncExecutionResult> ExecuteSynchronizeLockedAsync(
        SyncRequest request,
        PluggyOptions options,
        IReadOnlyList<string> itemIds,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        var startedAtUtc = timeProvider.GetUtcNow();
        var syncRunId = Guid.NewGuid();
        var warningsAndErrors = new List<string>();

        using var activity = ParabellumDiagnostics.ActivitySource.StartActivity("pluggy.sync", ActivityKind.Internal);
        activity?.SetTag("sync_run_id", syncRunId.ToString());
        activity?.SetTag("sync.trigger", request.TriggerSource);
        activity?.SetTag("sync.full_history", request.FullHistory);

        using var logScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["sync_run_id"] = syncRunId,
            ["trigger_source"] = request.TriggerSource,
            ["full_history"] = request.FullHistory
        });

        await RepairOrphanedRunningRunsAsync(startedAtUtc, cancellationToken).ConfigureAwait(false);

        await using (var startDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            startDb.SyncRuns.Add(new SyncRun
            {
                Id = syncRunId,
                TriggerSource = request.TriggerSource,
                IsFullSync = request.FullHistory,
                StartedAtUtc = startedAtUtc,
                Status = "running"
            });
            await startDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Starting Pluggy synchronization across {ItemCount} configured Meu Pluggy item(s).",
            itemIds.Count);

        var itemsProcessed = 0;
        var accountsProcessed = 0;
        var billsCreated = 0;
        var billsUpdated = 0;
        var txCreated = 0;
        var txUpdated = 0;
        var wasCancelled = false;
        var unhandledFailure = false;
        var todayInSaoPaulo = BrazilTime.ToBusinessDate(startedAtUtc);

        try
        {
            foreach (var itemId in itemIds)
            {
                var maskedItemId = SensitiveDataRedactor.MaskIdentifier(itemId);
                try
                {
                    // Fresh DbContext per item so a failure in one item never poisons the change tracker of subsequent items.
                    var itemCounters = await SyncSingleItemAsync(
                        itemId,
                        request.FullHistory,
                        options.IncrementalLookbackDays,
                        todayInSaoPaulo,
                        warningsAndErrors,
                        cancellationToken).ConfigureAwait(false);

                    if (itemCounters.ItemSynced)
                    {
                        itemsProcessed++;
                    }

                    accountsProcessed += itemCounters.AccountsProcessed;
                    billsCreated += itemCounters.BillsCreated;
                    billsUpdated += itemCounters.BillsUpdated;
                    txCreated += itemCounters.TransactionsCreated;
                    txUpdated += itemCounters.TransactionsUpdated;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    warningsAndErrors.Add("Synchronization cancelled before completing all configured items.");
                    throw;
                }
                catch (Exception ex)
                {
                    ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "pluggy"));
                    warningsAndErrors.Add($"Item {maskedItemId}: synchronization failed ({ex.GetType().Name}).");
                    logger.LogError(ex, "Failed to synchronize Pluggy item {MaskedItemId}: {RedactedMessage}", maskedItemId, SensitiveDataRedactor.Redact(ex.Message));
                }
            }

            // Reconcile internal transfers in an isolated DbContext
            await using (var reconcileDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                var pairedTransfers = await ReconcileInternalTransfersAsync(
                    reconcileDb,
                    request.FullHistory ? null : todayInSaoPaulo.AddDays(-options.IncrementalLookbackDays),
                    timeProvider.GetUtcNow(),
                    cancellationToken).ConfigureAwait(false);

                txUpdated += pairedTransfers;
            }

            // Rotate old sync_runs using injected TimeProvider
            await using (var pruneDb = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
            {
                await PruneExpiredSyncRunsAsync(pruneDb, databaseOptions.Value.SyncRunRetentionDays, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            wasCancelled = true;
            throw;
        }
        catch (Exception ex)
        {
            unhandledFailure = true;
            ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "pluggy"));
            warningsAndErrors.Add($"Post-item synchronization step failed ({ex.GetType().Name}).");
            logger.LogError(ex, "Post-item synchronization step failed: {RedactedMessage}", SensitiveDataRedactor.Redact(ex.Message));
            throw;
        }
        finally
        {
            stopwatch.Stop();
            var finishedAtUtc = timeProvider.GetUtcNow();

            var finalStatus = wasCancelled
                ? "cancelled"
                : unhandledFailure
                    ? (itemsProcessed > 0 ? "partial" : "failed")
                    : warningsAndErrors.Count switch
                    {
                        0 => "succeeded",
                        _ when itemsProcessed > 0 => "partial",
                        _ => "failed"
                    };

            await FinalizeSyncRunAsync(
                syncRunId,
                finalStatus,
                finishedAtUtc,
                itemsProcessed,
                accountsProcessed,
                billsCreated,
                billsUpdated,
                txCreated,
                txUpdated,
                warningsAndErrors).ConfigureAwait(false);

            ParabellumDiagnostics.SyncDurationMs.Record(
                stopwatch.Elapsed.TotalMilliseconds,
                new KeyValuePair<string, object?>("status", finalStatus));

            if (txCreated > 0)
            {
                ParabellumDiagnostics.TransactionsProcessed.Add(txCreated, new KeyValuePair<string, object?>("action", "created"));
            }

            if (txUpdated > 0)
            {
                ParabellumDiagnostics.TransactionsProcessed.Add(txUpdated, new KeyValuePair<string, object?>("action", "updated"));
            }

            if (finalStatus is "succeeded" or "partial")
            {
                ParabellumDiagnostics.RecordSuccessfulSyncTimestamp(finishedAtUtc);
            }

            logger.LogInformation(
                "Completed Pluggy synchronization with status {Status} in {DurationMs:F0} ms (items={ItemsProcessed}, accounts={AccountsProcessed}, billsCreated={BillsCreated}, billsUpdated={BillsUpdated}, txCreated={TransactionsCreated}, txUpdated={TransactionsUpdated}, warnings={WarningCount}).",
                finalStatus,
                stopwatch.Elapsed.TotalMilliseconds,
                itemsProcessed,
                accountsProcessed,
                billsCreated,
                billsUpdated,
                txCreated,
                txUpdated,
                warningsAndErrors.Count);
        }

        var completedAtUtc = timeProvider.GetUtcNow();
        var status = warningsAndErrors.Count switch
        {
            0 => "succeeded",
            _ when itemsProcessed > 0 => "partial",
            _ => "failed"
        };

        return new SyncExecutionResult(
            SyncRunId: syncRunId,
            Status: status,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: completedAtUtc,
            ItemsProcessed: itemsProcessed,
            AccountsProcessed: accountsProcessed,
            BillsCreated: billsCreated,
            BillsUpdated: billsUpdated,
            TransactionsCreated: txCreated,
            TransactionsUpdated: txUpdated,
            WarningsAndErrors: warningsAndErrors);
    }

    private async Task RepairOrphanedRunningRunsAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var orphanCutoff = nowUtc - OrphanRunThreshold;
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var orphaned = await db.SyncRuns
            .Where(x => x.Status == "running" && x.StartedAtUtc < orphanCutoff)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (orphaned.Count == 0)
        {
            return;
        }

        foreach (var run in orphaned)
        {
            run.Status = "failed";
            run.FinishedAtUtc = nowUtc;
            run.ErrorsJson = JsonSerializer.Serialize(OrphanedRunErrors);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        logger.LogWarning("Repaired {Count} orphaned running sync_run record(s).", orphaned.Count);
    }

    private async Task FinalizeSyncRunAsync(
        Guid syncRunId,
        string finalStatus,
        DateTimeOffset finishedAtUtc,
        int itemsProcessed,
        int accountsProcessed,
        int billsCreated,
        int billsUpdated,
        int txCreated,
        int txUpdated,
        List<string> warningsAndErrors)
    {
        try
        {
            await using var finalizeDb = await dbContextFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
            var syncRun = await finalizeDb.SyncRuns
                .FirstOrDefaultAsync(x => x.Id == syncRunId, CancellationToken.None)
                .ConfigureAwait(false);

            if (syncRun is null)
            {
                return;
            }

            syncRun.FinishedAtUtc = finishedAtUtc;
            syncRun.Status = finalStatus;
            syncRun.ItemsProcessed = itemsProcessed;
            syncRun.AccountsProcessed = accountsProcessed;
            syncRun.BillsCreated = billsCreated;
            syncRun.BillsUpdated = billsUpdated;
            syncRun.TransactionsCreated = txCreated;
            syncRun.TransactionsUpdated = txUpdated;
            syncRun.ErrorsJson = warningsAndErrors.Count > 0
                ? JsonSerializer.Serialize(warningsAndErrors)
                : null;

            await finalizeDb.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to finalize sync_run {SyncRunId} with status {Status}.", syncRunId, finalStatus);
        }
    }

    private async Task<ItemSyncCounters> SyncSingleItemAsync(
        string itemId,
        bool fullHistory,
        int lookbackDays,
        DateOnly todayInSaoPaulo,
        List<string> warningsAndErrors,
        CancellationToken cancellationToken)
    {
        using var itemActivity = ParabellumDiagnostics.ActivitySource.StartActivity("pluggy.sync.item");
        var maskedItemId = SensitiveDataRedactor.MaskIdentifier(itemId);
        itemActivity?.SetTag("pluggy.item_masked", maskedItemId);

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var nowUtc = timeProvider.GetUtcNow();
        var itemDto = await pluggyClient.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);

        var itemIdNormalized = PluggyRecordMapper.Truncate(itemDto.Id, 64);
        var connectorName = PluggyRecordMapper.Truncate(itemDto.ConnectorName, 160);
        var itemStatus = PluggyRecordMapper.Truncate(itemDto.Status, 64);
        var itemExecutionStatus = itemDto.ExecutionStatus is null ? null : PluggyRecordMapper.Truncate(itemDto.ExecutionStatus, 64);
        var itemErrorCode = itemDto.ErrorCode is null ? null : PluggyRecordMapper.Truncate(itemDto.ErrorCode, 128);
        var itemErrorMessage = itemDto.ErrorMessage is null ? null : PluggyRecordMapper.Truncate(itemDto.ErrorMessage, 512);

        var connection = await db.Connections
            .FirstOrDefaultAsync(x => x.PluggyItemId == itemIdNormalized, cancellationToken)
            .ConfigureAwait(false);

        if (connection is null)
        {
            connection = new Connection
            {
                PluggyItemId = itemIdNormalized,
                ConnectorName = connectorName,
                Status = itemStatus,
                ExecutionStatus = itemExecutionStatus,
                LastPluggyUpdatedAtUtc = itemDto.LastUpdatedAt,
                LastSyncedAtUtc = null,
                ConsentExpiresAtUtc = itemDto.ConsentExpiresAt,
                LastErrorCode = itemErrorCode,
                LastErrorMessage = itemErrorMessage,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            db.Connections.Add(connection);
        }
        else
        {
            connection.ConnectorName = connectorName;
            connection.Status = itemStatus;
            connection.ExecutionStatus = itemExecutionStatus;
            connection.LastPluggyUpdatedAtUtc = itemDto.LastUpdatedAt;
            connection.ConsentExpiresAtUtc = itemDto.ConsentExpiresAt;
            connection.LastErrorCode = itemErrorCode;
            connection.LastErrorMessage = itemErrorMessage;
            connection.UpdatedAtUtc = nowUtc;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        // Guard against syncing stale accounts when the Meu Pluggy item is in error or consent expired state.
        if (!PluggyRecordMapper.IsItemHealthyForSync(itemDto, nowUtc))
        {
            var reason = string.IsNullOrWhiteSpace(itemDto.ErrorCode)
                ? (itemDto.ConsentExpiresAt.HasValue && itemDto.ConsentExpiresAt.Value <= nowUtc
                    ? "CONSENT_EXPIRED"
                    : $"{itemDto.Status}/{itemDto.ExecutionStatus ?? "UNKNOWN"}")
                : itemDto.ErrorCode;
            warningsAndErrors.Add($"Item {maskedItemId}: unhealthy item state ({reason}); accounts not synced.");
            return new ItemSyncCounters { ItemSynced = false };
        }

        var accountsFetch = await pluggyClient.GetAccountsWithWarningsAsync(itemDto.Id, cancellationToken).ConfigureAwait(false);
        warningsAndErrors.AddRange(accountsFetch.Warnings);

        if (accountsFetch.Items.Count == 0)
        {
            warningsAndErrors.Add($"Item {maskedItemId}: Pluggy returned zero accounts.");
            return new ItemSyncCounters { ItemSynced = false };
        }

        var counters = new ItemSyncCounters();
        var seenAccountIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var accountDto in accountsFetch.Items)
        {
            var normalizedAccountId = PluggyRecordMapper.Truncate(accountDto.Id, 64);
            seenAccountIds.Add(normalizedAccountId);
            var account = await UpsertAccountAsync(db, connection, accountDto, nowUtc, warningsAndErrors, cancellationToken).ConfigureAwait(false);
            counters.AccountsProcessed++;

            var billDtos = Array.Empty<PluggyBillDto>() as IReadOnlyList<PluggyBillDto>;

            if (string.Equals(account.AccountType, "credit_card", StringComparison.OrdinalIgnoreCase))
            {
                var billsFetch = await pluggyClient.GetBillsWithWarningsAsync(accountDto.Id, cancellationToken).ConfigureAwait(false);
                warningsAndErrors.AddRange(billsFetch.Warnings);
                billDtos = billsFetch.Items;

                var billCounters = await UpsertBillsAsync(
                    db,
                    account,
                    billDtos,
                    todayInSaoPaulo,
                    nowUtc,
                    warningsAndErrors,
                    cancellationToken).ConfigureAwait(false);

                counters.BillsCreated += billCounters.Created;
                counters.BillsUpdated += billCounters.Updated;
            }

            // Build lookup against ALL persisted bills for this account (not only the current fetch page).
            var allAccountBillsByPluggyId = await db.Bills
                .Where(x => x.AccountId == account.Id)
                .ToDictionaryAsync(x => x.PluggyBillId, StringComparer.Ordinal, cancellationToken)
                .ConfigureAwait(false);

            var shouldFetchFullHistory = fullHistory || !account.InitialHistoryCompleted;
            DateOnly? fromDate = shouldFetchFullHistory
                ? null
                : todayInSaoPaulo.AddDays(-lookbackDays);

            var txFetch = await pluggyClient
                .GetTransactionsWithWarningsAsync(accountDto.Id, fromDate, cancellationToken)
                .ConfigureAwait(false);

            warningsAndErrors.AddRange(txFetch.Warnings);

            var txCounters = await UpsertTransactionsAsync(
                db,
                account,
                txFetch.Items,
                allAccountBillsByPluggyId,
                fromDate,
                todayInSaoPaulo,
                lookbackDays,
                nowUtc,
                cancellationToken).ConfigureAwait(false);

            counters.TransactionsCreated += txCounters.Created;
            counters.TransactionsUpdated += txCounters.Updated;

            // Mark initial full history complete only after a full fetch finishes without pagination truncation.
            if (shouldFetchFullHistory && !txFetch.IsTruncated && !account.InitialHistoryCompleted)
            {
                account.InitialHistoryCompleted = true;
                account.UpdatedAtUtc = nowUtc;
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }

            // Update bill paid/reverted status using 1:1 payment allocation
            if (allAccountBillsByPluggyId.Count > 0)
            {
                counters.BillsUpdated += await RefreshPaidBillsFromTransactionsAsync(
                    db,
                    account,
                    todayInSaoPaulo,
                    nowUtc,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        // Deactivate accounts that disappeared from Pluggy for this connection (only when listing was not truncated)
        if (!accountsFetch.IsTruncated)
        {
            var missingAccounts = await db.Accounts
                .Where(x => x.ConnectionId == connection.Id && x.IsActive && !seenAccountIds.Contains(x.PluggyAccountId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var missing in missingAccounts)
            {
                missing.IsActive = false;
                missing.UpdatedAtUtc = nowUtc;
            }
        }

        // Advance LastSyncedAtUtc only after all accounts for this item completed cleanly
        var syncedAtUtc = timeProvider.GetUtcNow();
        connection.LastSyncedAtUtc = syncedAtUtc;
        connection.UpdatedAtUtc = syncedAtUtc;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        counters.ItemSynced = true;
        return counters;
    }

    private static async Task<Account> UpsertAccountAsync(
        ParabellumDbContext db,
        Connection connection,
        PluggyAccountDto dto,
        DateTimeOffset nowUtc,
        List<string> warningsAndErrors,
        CancellationToken cancellationToken)
    {
        var pluggyAccountId = PluggyRecordMapper.Truncate(dto.Id, 64);
        var accountType = PluggyRecordMapper.MapAccountType(dto.Type, dto.Subtype);
        var subtype = dto.Subtype is null ? null : PluggyRecordMapper.Truncate(dto.Subtype, 64);
        var lastFourDigits = dto.LastFourDigits is null ? null : PluggyRecordMapper.Truncate(dto.LastFourDigits, 4);
        var currencyCode = PluggyRecordMapper.Truncate(string.IsNullOrWhiteSpace(dto.CurrencyCode) ? "BRL" : dto.CurrencyCode.Trim().ToUpperInvariant(), 8);
        var closingDay = dto.CreditData?.BalanceCloseDate is { } closeDate ? (short?)closeDate.Day : null;
        var dueDay = dto.CreditData?.BalanceDueDate is { } dueDate ? (short?)dueDate.Day : null;

        var account = await db.Accounts
            .FirstOrDefaultAsync(x => x.PluggyAccountId == pluggyAccountId, cancellationToken)
            .ConfigureAwait(false);

        if (account is null)
        {
            if (!dto.Balance.HasValue)
            {
                warningsAndErrors.Add($"Account {SensitiveDataRedactor.MaskIdentifier(dto.Id)} had null balance on initial import; stored null.");
            }

            account = new Account
            {
                ConnectionId = connection.Id,
                PluggyAccountId = pluggyAccountId,
                AccountType = accountType,
                Subtype = subtype,
                Name = PluggyRecordMapper.Truncate(dto.Name, 200),
                InstitutionName = PluggyRecordMapper.Truncate(connection.ConnectorName, 160),
                Balance = dto.Balance,
                CreditLimit = dto.CreditData?.CreditLimit,
                AvailableCreditLimit = dto.CreditData?.AvailableCreditLimit,
                CurrencyCode = currencyCode,
                LastFourDigits = lastFourDigits,
                ClosingDay = closingDay,
                DueDay = dueDay,
                CurrentBalanceCloseDate = dto.CreditData?.BalanceCloseDate,
                CurrentBalanceDueDate = dto.CreditData?.BalanceDueDate,
                IsActive = true,
                InitialHistoryCompleted = false,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            db.Accounts.Add(account);
        }
        else
        {
            account.ConnectionId = connection.Id;
            account.AccountType = accountType;
            account.Subtype = subtype;
            account.Name = PluggyRecordMapper.Truncate(dto.Name, 200);
            account.InstitutionName = PluggyRecordMapper.Truncate(connection.ConnectorName, 160);
            // Preserve previous balance when Pluggy omits balance on a partial payload
            if (dto.Balance.HasValue)
            {
                account.Balance = dto.Balance.Value;
            }
            else
            {
                warningsAndErrors.Add($"Account {SensitiveDataRedactor.MaskIdentifier(dto.Id)} returned null balance; preserved previous balance.");
            }

            account.CreditLimit = dto.CreditData?.CreditLimit ?? account.CreditLimit;
            account.AvailableCreditLimit = dto.CreditData?.AvailableCreditLimit ?? account.AvailableCreditLimit;
            account.CurrencyCode = currencyCode;
            account.LastFourDigits = lastFourDigits ?? account.LastFourDigits;
            account.ClosingDay = closingDay ?? account.ClosingDay;
            account.DueDay = dueDay ?? account.DueDay;
            account.CurrentBalanceCloseDate = dto.CreditData?.BalanceCloseDate ?? account.CurrentBalanceCloseDate;
            account.CurrentBalanceDueDate = dto.CreditData?.BalanceDueDate ?? account.CurrentBalanceDueDate;
            account.IsActive = true;
            account.UpdatedAtUtc = nowUtc;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return account;
    }

    private static async Task<(int Created, int Updated)> UpsertBillsAsync(
        ParabellumDbContext db,
        Account account,
        IReadOnlyList<PluggyBillDto> billDtos,
        DateOnly todayInSaoPaulo,
        DateTimeOffset nowUtc,
        List<string> warningsAndErrors,
        CancellationToken cancellationToken)
    {
        var existingBills = await db.Bills
            .Where(x => x.AccountId == account.Id)
            .ToDictionaryAsync(x => x.PluggyBillId, StringComparer.Ordinal, cancellationToken)
            .ConfigureAwait(false);

        var created = 0;
        var updated = 0;

        foreach (var dto in billDtos)
        {
            var billId = PluggyRecordMapper.Truncate(dto.Id, 64);
            var billCurrency = PluggyRecordMapper.Truncate(
                string.IsNullOrWhiteSpace(dto.CurrencyCode) ? account.CurrencyCode : dto.CurrencyCode.Trim().ToUpperInvariant(),
                8);

            if (!dto.TotalAmount.HasValue)
            {
                warningsAndErrors.Add($"Bill {SensitiveDataRedactor.MaskIdentifier(billId)} returned null totalAmount; not marking as paid.");
            }

            var status = PluggyRecordMapper.DetermineBillStatus(
                dto,
                account.CurrentBalanceDueDate,
                account.Balance,
                hasPaymentMatched: false,
                todayInSaoPaulo);

            if (!existingBills.TryGetValue(billId, out var bill))
            {
                bill = new Bill
                {
                    AccountId = account.Id,
                    PluggyBillId = billId,
                    TotalAmount = dto.TotalAmount,
                    MinimumPaymentAmount = dto.MinimumPaymentAmount,
                    CurrencyCode = billCurrency,
                    ClosingDate = dto.ClosingDate,
                    DueDate = dto.DueDate,
                    Status = status,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };
                db.Bills.Add(bill);
                existingBills[billId] = bill;
                created++;
            }
            else
            {
                var nextTotal = dto.TotalAmount ?? bill.TotalAmount;
                if (bill.TotalAmount != nextTotal ||
                    bill.MinimumPaymentAmount != dto.MinimumPaymentAmount ||
                    !string.Equals(bill.CurrencyCode, billCurrency, StringComparison.Ordinal) ||
                    bill.ClosingDate != dto.ClosingDate ||
                    bill.DueDate != dto.DueDate ||
                    (!string.Equals(bill.Status, "paid", StringComparison.OrdinalIgnoreCase) && bill.Status != status))
                {
                    bill.TotalAmount = nextTotal;
                    bill.MinimumPaymentAmount = dto.MinimumPaymentAmount;
                    bill.CurrencyCode = billCurrency;
                    bill.ClosingDate = dto.ClosingDate;
                    bill.DueDate = dto.DueDate;
                    if (!string.Equals(bill.Status, "paid", StringComparison.OrdinalIgnoreCase))
                    {
                        bill.Status = status;
                    }

                    bill.UpdatedAtUtc = nowUtc;
                    updated++;
                }
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (created, updated);
    }

    private async Task<(int Created, int Updated)> UpsertTransactionsAsync(
        ParabellumDbContext db,
        Account account,
        IReadOnlyList<PluggyTransactionDto> incomingDtos,
        Dictionary<string, Bill> allAccountBillsByPluggyId,
        DateOnly? windowFromDate,
        DateOnly todayInSaoPaulo,
        int lookbackDays,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        _ = lookbackDays;
        var incomingPluggyIds = incomingDtos
            .Select(x => PluggyRecordMapper.Truncate(x.Id, 64))
            .ToHashSet(StringComparer.Ordinal);

        var minLookupDate = (incomingDtos.Count > 0
            ? (windowFromDate ?? incomingDtos.Min(x => BrazilTime.ToBusinessDate(x.OccurredAt)))
            : (windowFromDate ?? todayInSaoPaulo)).AddDays(-5);

        var candidateExisting = await db.Transactions
            .Where(x => x.AccountId == account.Id &&
                        (incomingPluggyIds.Contains(x.PluggyTransactionId) || x.BusinessDate >= minLookupDate))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var existingByPluggyId = candidateExisting
            .ToDictionary(x => x.PluggyTransactionId, StringComparer.Ordinal);

        // Pending transactions that disappeared from the active Pluggy batch are candidates
        // for pending -> posted ID rotation reconciliation (Level 2 deduplication).
        var unmatchedPendingCandidates = candidateExisting
            .Where(x => string.Equals(x.Status, "pending", StringComparison.OrdinalIgnoreCase) &&
                        !incomingPluggyIds.Contains(x.PluggyTransactionId))
            .ToList();

        var created = 0;
        var updated = 0;

        foreach (var dto in incomingDtos)
        {
            var txId = PluggyRecordMapper.Truncate(dto.Id, 64);
            var businessDate = BrazilTime.ToBusinessDate(dto.OccurredAt);
            var signedAmount = PluggyRecordMapper.NormalizeSignedAmount(account.AccountType, dto.Amount, dto.Type);
            var normalizedMerchant = PluggyRecordMapper.Truncate(
                TransactionFingerprint.NormalizeMerchant(
                    dto.MerchantName ?? dto.MerchantBusinessName,
                    dto.Description),
                200);
            var dedupHash = TransactionFingerprint.ComputeDedupHash(
                account.Id,
                signedAmount,
                normalizedMerchant,
                dto.Description);
            var status = PluggyRecordMapper.MapTransactionStatus(dto.Status);
            var currencyCode = dto.IsAmountInAccountCurrency
                ? account.CurrencyCode
                : PluggyRecordMapper.Truncate(
                    string.IsNullOrWhiteSpace(dto.CurrencyCode) ? account.CurrencyCode : dto.CurrencyCode.Trim().ToUpperInvariant(),
                    8);
            var (installmentCurrent, installmentTotal) = TransactionFingerprint.DetectInstallments(
                dto.CreditCardMetadata?.InstallmentNumber,
                dto.CreditCardMetadata?.TotalInstallments,
                dto.Description,
                businessDate);
            var flowType = TransactionFingerprint.ClassifyInitialFlowType(
                account.AccountType,
                signedAmount,
                dto.DescriptionRaw ?? dto.Description,
                dto.OperationType);

            Guid? resolvedBillId = null;
            if (!string.IsNullOrWhiteSpace(dto.CreditCardMetadata?.BillId) &&
                allAccountBillsByPluggyId.TryGetValue(PluggyRecordMapper.Truncate(dto.CreditCardMetadata.BillId.Trim(), 64), out var linkedBill))
            {
                resolvedBillId = linkedBill.Id;
            }

            if (!existingByPluggyId.TryGetValue(txId, out var target) &&
                string.Equals(status, "posted", StringComparison.OrdinalIgnoreCase))
            {
                target = TryFindUniquePendingFallbackMatch(
                    unmatchedPendingCandidates,
                    dedupHash,
                    signedAmount,
                    normalizedMerchant,
                    currencyCode,
                    resolvedBillId,
                    installmentCurrent,
                    installmentTotal,
                    businessDate);
                if (target is not null)
                {
                    unmatchedPendingCandidates.Remove(target);
                    existingByPluggyId.Remove(target.PluggyTransactionId);
                    existingByPluggyId[txId] = target;
                }
            }

            if (target is null)
            {
                var (categoryName, categorySource) = PluggyRecordMapper.ResolvePluggyCategory(dto.Category);
                var entity = new Transaction
                {
                    AccountId = account.Id,
                    BillId = resolvedBillId,
                    PluggyTransactionId = txId,
                    DedupHash = dedupHash,
                    BusinessDate = businessDate,
                    OccurredAtUtc = dto.OccurredAt.ToUniversalTime(),
                    OriginalDescription = PluggyRecordMapper.Truncate(dto.Description, 512),
                    NormalizedMerchant = normalizedMerchant,
                    SignedAmount = signedAmount,
                    CurrencyCode = currencyCode,
                    PluggyCategory = dto.Category is null ? null : PluggyRecordMapper.Truncate(dto.Category, 160),
                    FinalCategoryName = PluggyRecordMapper.Truncate(categoryName, 120),
                    CategorySource = categorySource,
                    FlowType = flowType,
                    Status = status,
                    InstallmentCurrent = installmentCurrent,
                    InstallmentTotal = installmentTotal,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };

                db.Transactions.Add(entity);
                existingByPluggyId[txId] = entity;
                created++;
                continue;
            }

            if (ApplyTransactionUpdatesIfChanged(
                    target,
                    dto,
                    txId,
                    currencyCode,
                    resolvedBillId,
                    dedupHash,
                    businessDate,
                    normalizedMerchant,
                    signedAmount,
                    flowType,
                    status,
                    installmentCurrent,
                    installmentTotal,
                    nowUtc))
            {
                updated++;
            }
        }

        // Expire stale pending transactions that vanished from the active Pluggy window past PendingExpirationDays
        var expirationCutoffDate = todayInSaoPaulo.AddDays(-Math.Max(1, pluggyOptions.Value.PendingExpirationDays));
        var stalePendings = unmatchedPendingCandidates
            .Where(p => p.BusinessDate <= expirationCutoffDate &&
                        (!windowFromDate.HasValue || p.BusinessDate >= windowFromDate.Value))
            .ToList();

        if (stalePendings.Count > 0)
        {
            db.Transactions.RemoveRange(stalePendings);
            updated += stalePendings.Count;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (created, updated);
    }

    private static Transaction? TryFindUniquePendingFallbackMatch(
        List<Transaction> pendingCandidates,
        string incomingDedupHash,
        decimal signedAmount,
        string normalizedMerchant,
        string currencyCode,
        Guid? resolvedBillId,
        short? installmentCurrent,
        short? installmentTotal,
        DateOnly incomingBusinessDate)
    {
        bool IsCompatibleCandidate(Transaction candidate)
        {
            var deltaDays = incomingBusinessDate.DayNumber - candidate.BusinessDate.DayNumber;
            if (deltaDays is < -1 or > 3)
            {
                return false;
            }

            if (!string.Equals(candidate.CurrencyCode, currencyCode, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (candidate.BillId.HasValue && resolvedBillId.HasValue && candidate.BillId.Value != resolvedBillId.Value)
            {
                return false;
            }

            if ((candidate.InstallmentCurrent.HasValue || installmentCurrent.HasValue) &&
                (candidate.InstallmentCurrent != installmentCurrent || candidate.InstallmentTotal != installmentTotal))
            {
                return false;
            }

            return true;
        }

        var exactHashMatches = pendingCandidates
            .Where(candidate =>
                IsCompatibleCandidate(candidate) &&
                string.Equals(candidate.DedupHash, incomingDedupHash, StringComparison.Ordinal))
            .OrderBy(candidate => Math.Abs(incomingBusinessDate.DayNumber - candidate.BusinessDate.DayNumber))
            .ToList();

        if (exactHashMatches.Count == 1)
        {
            return exactHashMatches[0];
        }

        if (exactHashMatches.Count > 1)
        {
            var bestDistance = Math.Abs(incomingBusinessDate.DayNumber - exactHashMatches[0].BusinessDate.DayNumber);
            var secondDistance = Math.Abs(incomingBusinessDate.DayNumber - exactHashMatches[1].BusinessDate.DayNumber);
            return bestDistance < secondDistance ? exactHashMatches[0] : null;
        }

        // Forbid loose fallback when merchant is generic/unknown or too short
        if (string.Equals(normalizedMerchant, "UNKNOWN", StringComparison.OrdinalIgnoreCase) ||
            normalizedMerchant.Length < 3)
        {
            return null;
        }

        // Fall back to merchant+amount only when there is a single unambiguous candidate in the settlement window
        var looseMatches = pendingCandidates
            .Where(candidate =>
                IsCompatibleCandidate(candidate) &&
                candidate.SignedAmount == signedAmount &&
                string.Equals(candidate.NormalizedMerchant, normalizedMerchant, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return looseMatches.Count == 1 ? looseMatches[0] : null;
    }

    private static bool ApplyTransactionUpdatesIfChanged(
        Transaction target,
        PluggyTransactionDto dto,
        string txId,
        string currencyCode,
        Guid? resolvedBillId,
        string dedupHash,
        DateOnly businessDate,
        string normalizedMerchant,
        decimal signedAmount,
        string initialFlowType,
        string status,
        short? installmentCurrent,
        short? installmentTotal,
        DateTimeOffset nowUtc)
    {
        var changed = false;

        if (!string.Equals(target.PluggyTransactionId, txId, StringComparison.Ordinal))
        {
            target.PluggyTransactionId = txId;
            changed = true;
        }

        // Always reconcile BillId including clearing stale/removed links when Pluggy omits billId.
        if (target.BillId != resolvedBillId)
        {
            target.BillId = resolvedBillId;
            changed = true;
        }

        if (!string.Equals(target.DedupHash, dedupHash, StringComparison.Ordinal))
        {
            target.DedupHash = dedupHash;
            changed = true;
        }

        if (target.BusinessDate != businessDate)
        {
            target.BusinessDate = businessDate;
            changed = true;
        }

        var occurredUtc = dto.OccurredAt.ToUniversalTime();
        if (target.OccurredAtUtc != occurredUtc)
        {
            target.OccurredAtUtc = occurredUtc;
            changed = true;
        }

        var truncatedDescription = PluggyRecordMapper.Truncate(dto.Description, 512);
        if (!string.Equals(target.OriginalDescription, truncatedDescription, StringComparison.Ordinal))
        {
            target.OriginalDescription = truncatedDescription;
            changed = true;
        }

        if (!string.Equals(target.NormalizedMerchant, normalizedMerchant, StringComparison.Ordinal))
        {
            target.NormalizedMerchant = normalizedMerchant;
            changed = true;
        }

        if (target.SignedAmount != signedAmount)
        {
            target.SignedAmount = signedAmount;
            changed = true;
        }

        if (!string.Equals(target.CurrencyCode, currencyCode, StringComparison.Ordinal))
        {
            target.CurrencyCode = currencyCode;
            changed = true;
        }

        var truncatedPluggyCategory = dto.Category is null ? null : PluggyRecordMapper.Truncate(dto.Category, 160);
        if (!string.Equals(target.PluggyCategory, truncatedPluggyCategory, StringComparison.Ordinal))
        {
            target.PluggyCategory = truncatedPluggyCategory;
            changed = true;
        }

        // Never overwrite manual categories chosen in Notion or via CLI, nor YAML rule classifications.
        if (!PluggyRecordMapper.IsManualCategoryProtected(target.CategorySource) &&
            !string.Equals(target.CategorySource, "rule", StringComparison.OrdinalIgnoreCase))
        {
            var (resolvedCategory, resolvedSource) = PluggyRecordMapper.ResolvePluggyCategory(truncatedPluggyCategory);
            var truncatedFinal = PluggyRecordMapper.Truncate(resolvedCategory, 120);
            if (!string.Equals(target.FinalCategoryName, truncatedFinal, StringComparison.Ordinal) ||
                !string.Equals(target.CategorySource, resolvedSource, StringComparison.Ordinal))
            {
                target.FinalCategoryName = truncatedFinal;
                target.CategorySource = resolvedSource;
                changed = true;
            }
        }

        // Preserve previously paired internal_transfer classifications during re-syncs
        if (!string.Equals(target.FlowType, "internal_transfer", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(target.FlowType, initialFlowType, StringComparison.Ordinal))
        {
            target.FlowType = initialFlowType;
            changed = true;
        }

        if (!string.Equals(target.Status, status, StringComparison.Ordinal))
        {
            target.Status = status;
            changed = true;
        }

        if (target.InstallmentCurrent != installmentCurrent || target.InstallmentTotal != installmentTotal)
        {
            target.InstallmentCurrent = installmentCurrent;
            target.InstallmentTotal = installmentTotal;
            changed = true;
        }

        if (changed)
        {
            target.UpdatedAtUtc = nowUtc;
        }

        return changed;
    }

    private static async Task<int> RefreshPaidBillsFromTransactionsAsync(
        ParabellumDbContext db,
        Account account,
        DateOnly todayInSaoPaulo,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var bills = await db.Bills
            .Where(x => x.AccountId == account.Id)
            .OrderBy(x => x.DueDate)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (bills.Count == 0)
        {
            return 0;
        }

        var availablePayments = await db.Transactions
            .Where(x => x.AccountId == account.Id &&
                        x.Status == "posted" &&
                        x.FlowType == "bill_payment" &&
                        x.SignedAmount > 0m)
            .OrderBy(x => x.BusinessDate)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var consumedPaymentIds = new HashSet<Guid>();
        var updatedCount = 0;

        foreach (var bill in bills)
        {
            var paymentWindowStart = bill.ClosingDate ?? bill.DueDate.AddDays(-15);
            var paymentWindowEnd = bill.DueDate.AddDays(20);
            var matchedAmount = 0m;

            foreach (var payment in availablePayments.Where(p => !consumedPaymentIds.Contains(p.Id)))
            {
                var explicitMatch = payment.BillId.HasValue && payment.BillId.Value == bill.Id;
                var windowMatch = !payment.BillId.HasValue &&
                                  payment.BusinessDate >= paymentWindowStart &&
                                  payment.BusinessDate <= paymentWindowEnd;

                if (!explicitMatch && !windowMatch)
                {
                    continue;
                }

                matchedAmount += payment.SignedAmount;
                consumedPaymentIds.Add(payment.Id);

                if (bill.TotalAmount is > 0m && matchedAmount >= bill.TotalAmount.Value * 0.95m)
                {
                    break;
                }
            }

            var hasPaymentMatched = bill.TotalAmount is > 0m && matchedAmount >= bill.TotalAmount.Value * 0.95m;
            var dto = new PluggyBillDto(bill.PluggyBillId, bill.DueDate, bill.ClosingDate, bill.TotalAmount, bill.CurrencyCode, bill.MinimumPaymentAmount);
            var recomputedStatus = PluggyRecordMapper.DetermineBillStatus(
                dto,
                account.CurrentBalanceDueDate,
                account.Balance,
                hasPaymentMatched,
                todayInSaoPaulo);

            if (!string.Equals(bill.Status, recomputedStatus, StringComparison.Ordinal))
            {
                bill.Status = recomputedStatus;
                bill.UpdatedAtUtc = nowUtc;
                updatedCount++;
            }
        }

        if (updatedCount > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return updatedCount;
    }

    private static async Task<int> ReconcileInternalTransfersAsync(
        ParabellumDbContext db,
        DateOnly? fromDate,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var bankAccountIds = await db.Accounts
            .Where(x => x.AccountType == "checking" || x.AccountType == "savings")
            .Select(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (bankAccountIds.Count < 2)
        {
            return 0;
        }

        var query = db.Transactions
            .Where(x => bankAccountIds.Contains(x.AccountId));

        if (fromDate.HasValue)
        {
            var safeStart = fromDate.Value.AddDays(-2);
            query = query.Where(x => x.BusinessDate >= safeStart);
        }

        var allWindowTx = await query.ToListAsync(cancellationToken).ConfigureAwait(false);
        var byId = allWindowTx.ToDictionary(x => x.Id);
        var updatedRows = 0;

        foreach (var tx in allWindowTx.Where(x => x.PairedTransactionId.HasValue).ToList())
        {
            if (!tx.PairedTransactionId.HasValue)
            {
                continue;
            }

            var partnerId = tx.PairedTransactionId.Value;
            var isValidPair =
                byId.TryGetValue(partnerId, out var partner) &&
                partner.PairedTransactionId == tx.Id &&
                partner.AccountId != tx.AccountId &&
                string.Equals(tx.Status, "posted", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(partner.Status, "posted", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(tx.FlowType, "internal_transfer", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(partner.FlowType, "internal_transfer", StringComparison.OrdinalIgnoreCase) &&
                tx.SignedAmount == -partner.SignedAmount &&
                Math.Abs(tx.BusinessDate.DayNumber - partner.BusinessDate.DayNumber) <= 1;

            if (!isValidPair)
            {
                tx.PairedTransactionId = null;
                tx.FlowType = tx.SignedAmount >= 0m ? "income" : "expense";
                tx.UpdatedAtUtc = nowUtc;
                updatedRows++;

                if (byId.TryGetValue(partnerId, out var stalePartner) && stalePartner.PairedTransactionId == tx.Id)
                {
                    stalePartner.PairedTransactionId = null;
                    stalePartner.FlowType = stalePartner.SignedAmount >= 0m ? "income" : "expense";
                    stalePartner.UpdatedAtUtc = nowUtc;
                    updatedRows++;
                }
            }
        }

        var eligibleUnpaired = allWindowTx
            .Where(x => !x.PairedTransactionId.HasValue &&
                        string.Equals(x.Status, "posted", StringComparison.OrdinalIgnoreCase) &&
                        x.FlowType is "expense" or "income" or "internal_transfer" &&
                        (string.Equals(x.FlowType, "internal_transfer", StringComparison.OrdinalIgnoreCase) ||
                         TransactionFingerprint.HasTransferHint(x.OriginalDescription, x.NormalizedMerchant, null)))
            .ToList();

        var outflows = eligibleUnpaired.Where(x => x.SignedAmount < 0m).OrderBy(x => x.BusinessDate).ToList();
        var availableInflows = eligibleUnpaired.Where(x => x.SignedAmount > 0m).OrderBy(x => x.BusinessDate).ToList();

        foreach (var outflow in outflows)
        {
            var absAmount = Math.Abs(outflow.SignedAmount);
            var matchingInflow = availableInflows.FirstOrDefault(inflow =>
                inflow.AccountId != outflow.AccountId &&
                inflow.SignedAmount == absAmount &&
                Math.Abs(inflow.BusinessDate.DayNumber - outflow.BusinessDate.DayNumber) <= 1);

            if (matchingInflow is null)
            {
                continue;
            }

            availableInflows.Remove(matchingInflow);

            outflow.PairedTransactionId = matchingInflow.Id;
            if (!string.Equals(outflow.FlowType, "internal_transfer", StringComparison.Ordinal))
            {
                outflow.FlowType = "internal_transfer";
            }

            outflow.UpdatedAtUtc = nowUtc;
            updatedRows++;

            matchingInflow.PairedTransactionId = outflow.Id;
            if (!string.Equals(matchingInflow.FlowType, "internal_transfer", StringComparison.Ordinal))
            {
                matchingInflow.FlowType = "internal_transfer";
            }

            matchingInflow.UpdatedAtUtc = nowUtc;
            updatedRows++;
        }

        if (updatedRows > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return updatedRows;
    }

    private static async Task PruneExpiredSyncRunsAsync(
        ParabellumDbContext db,
        int retentionDays,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var cutoffUtc = nowUtc.AddDays(-Math.Max(7, retentionDays));
        var expiredRuns = await db.SyncRuns
            .Where(x => x.StartedAtUtc < cutoffUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (expiredRuns.Count > 0)
        {
            db.SyncRuns.RemoveRange(expiredRuns);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateConfiguration(PluggyOptions options, IReadOnlyList<string> itemIds)
    {
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new InvalidOperationException("Pluggy ClientId and ClientSecret must be configured via environment variables.");
        }

        if (itemIds.Count == 0)
        {
            throw new InvalidOperationException("At least one Pluggy itemId must be configured (Pluggy:ItemIds or Pluggy:ItemIdsCsv).");
        }

        if (itemIds.Count > PluggyOptions.MeuPluggyMaxConnections)
        {
            throw new InvalidOperationException(
                $"Meu Pluggy personal use supports up to {PluggyOptions.MeuPluggyMaxConnections} active connections, but {itemIds.Count} itemIds were configured.");
        }
    }

    public void Dispose() => _syncLock.Dispose();

    private sealed class ItemSyncCounters
    {
        public bool ItemSynced { get; set; }
        public int AccountsProcessed { get; set; }
        public int BillsCreated { get; set; }
        public int BillsUpdated { get; set; }
        public int TransactionsCreated { get; set; }
        public int TransactionsUpdated { get; set; }
    }
}
