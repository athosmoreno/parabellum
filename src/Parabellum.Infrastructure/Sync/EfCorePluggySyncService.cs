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
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public async Task<SyncExecutionResult> SynchronizeAsync(
        SyncRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = pluggyOptions.Value;
        var itemIds = options.GetDistinctItemIds();
        ValidateConfiguration(options, itemIds);

        if (!await _syncLock.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("Another synchronization run is already in progress.");
        }

        try
        {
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

        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var syncRun = new SyncRun
        {
            Id = syncRunId,
            TriggerSource = request.TriggerSource,
            IsFullSync = request.FullHistory,
            StartedAtUtc = startedAtUtc,
            Status = "running"
        };

        db.SyncRuns.Add(syncRun);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Starting Pluggy synchronization across {ItemCount} configured Meu Pluggy item(s).",
            itemIds.Count);

        var itemsProcessed = 0;
        var accountsProcessed = 0;
        var billsCreated = 0;
        var billsUpdated = 0;
        var txCreated = 0;
        var txUpdated = 0;
        var todayInSaoPaulo = BrazilTime.ToBusinessDate(startedAtUtc);

        foreach (var itemId in itemIds)
        {
            var maskedItemId = SensitiveDataRedactor.MaskIdentifier(itemId);
            try
            {
                var itemCounters = await SyncSingleItemAsync(
                    db,
                    itemId,
                    request.FullHistory,
                    options.IncrementalLookbackDays,
                    todayInSaoPaulo,
                    cancellationToken).ConfigureAwait(false);

                itemsProcessed++;
                accountsProcessed += itemCounters.AccountsProcessed;
                billsCreated += itemCounters.BillsCreated;
                billsUpdated += itemCounters.BillsUpdated;
                txCreated += itemCounters.TransactionsCreated;
                txUpdated += itemCounters.TransactionsUpdated;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                ParabellumDiagnostics.IntegrationErrors.Add(1, new KeyValuePair<string, object?>("integration", "pluggy"));
                var redactedError = SensitiveDataRedactor.Redact(ex.Message);
                warningsAndErrors.Add($"Item {maskedItemId}: {redactedError}");
                logger.LogError(ex, "Failed to synchronize Pluggy item {MaskedItemId}: {RedactedMessage}", maskedItemId, redactedError);
            }
        }

        // Pair cross-account internal transfers across checking/savings accounts in the recent window
        var pairedTransfers = await ReconcileInternalTransfersAsync(
            db,
            request.FullHistory ? null : todayInSaoPaulo.AddDays(-options.IncrementalLookbackDays),
            timeProvider.GetUtcNow(),
            cancellationToken).ConfigureAwait(false);

        txUpdated += pairedTransfers;

        // Rotate old sync_runs to keep Supabase database well below 500 MB free plan quota
        await PruneExpiredSyncRunsAsync(db, databaseOptions.Value.SyncRunRetentionDays, cancellationToken).ConfigureAwait(false);

        stopwatch.Stop();
        var finishedAtUtc = timeProvider.GetUtcNow();

        var finalStatus = warningsAndErrors.Count switch
        {
            0 => "succeeded",
            _ when itemsProcessed > 0 => "partial",
            _ => "failed"
        };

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

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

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
            "Completed Pluggy synchronization with status {Status} in {DurationMs:F0} ms (items={ItemsProcessed}, accounts={AccountsProcessed}, billsCreated={BillsCreated}, billsUpdated={BillsUpdated}, txCreated={TransactionsCreated}, txUpdated={TransactionsUpdated}).",
            finalStatus,
            stopwatch.Elapsed.TotalMilliseconds,
            itemsProcessed,
            accountsProcessed,
            billsCreated,
            billsUpdated,
            txCreated,
            txUpdated);

        return new SyncExecutionResult(
            SyncRunId: syncRunId,
            Status: finalStatus,
            StartedAtUtc: startedAtUtc,
            FinishedAtUtc: finishedAtUtc,
            ItemsProcessed: itemsProcessed,
            AccountsProcessed: accountsProcessed,
            BillsCreated: billsCreated,
            BillsUpdated: billsUpdated,
            TransactionsCreated: txCreated,
            TransactionsUpdated: txUpdated,
            WarningsAndErrors: warningsAndErrors);
    }

    private async Task<ItemSyncCounters> SyncSingleItemAsync(
        ParabellumDbContext db,
        string itemId,
        bool fullHistory,
        int lookbackDays,
        DateOnly todayInSaoPaulo,
        CancellationToken cancellationToken)
    {
        using var itemActivity = ParabellumDiagnostics.ActivitySource.StartActivity("pluggy.sync.item");
        itemActivity?.SetTag("pluggy.item_masked", SensitiveDataRedactor.MaskIdentifier(itemId));

        var nowUtc = timeProvider.GetUtcNow();
        var itemDto = await pluggyClient.GetItemAsync(itemId, cancellationToken).ConfigureAwait(false);

        var connection = await db.Connections
            .FirstOrDefaultAsync(x => x.PluggyItemId == itemDto.Id, cancellationToken)
            .ConfigureAwait(false);

        if (connection is null)
        {
            connection = new Connection
            {
                PluggyItemId = itemDto.Id,
                ConnectorName = itemDto.ConnectorName,
                Status = itemDto.Status,
                ExecutionStatus = itemDto.ExecutionStatus,
                LastPluggyUpdatedAtUtc = itemDto.LastUpdatedAt,
                LastSyncedAtUtc = nowUtc,
                ConsentExpiresAtUtc = itemDto.ConsentExpiresAt,
                LastErrorCode = itemDto.ErrorCode,
                LastErrorMessage = itemDto.ErrorMessage,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            db.Connections.Add(connection);
        }
        else
        {
            connection.ConnectorName = itemDto.ConnectorName;
            connection.Status = itemDto.Status;
            connection.ExecutionStatus = itemDto.ExecutionStatus;
            connection.LastPluggyUpdatedAtUtc = itemDto.LastUpdatedAt;
            connection.LastSyncedAtUtc = nowUtc;
            connection.ConsentExpiresAtUtc = itemDto.ConsentExpiresAt;
            connection.LastErrorCode = itemDto.ErrorCode;
            connection.LastErrorMessage = itemDto.ErrorMessage;
            connection.UpdatedAtUtc = nowUtc;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var accountDtos = await pluggyClient.GetAccountsAsync(itemDto.Id, cancellationToken).ConfigureAwait(false);
        var counters = new ItemSyncCounters();

        foreach (var accountDto in accountDtos)
        {
            var account = await UpsertAccountAsync(db, connection, accountDto, nowUtc, cancellationToken).ConfigureAwait(false);
            counters.AccountsProcessed++;

            var billMapByPluggyId = new Dictionary<string, Bill>(StringComparer.Ordinal);
            IReadOnlyList<PluggyBillDto> billDtos = [];

            if (string.Equals(account.AccountType, "credit_card", StringComparison.OrdinalIgnoreCase))
            {
                billDtos = await pluggyClient.GetBillsAsync(accountDto.Id, cancellationToken).ConfigureAwait(false);
                var billCounters = await UpsertBillsAsync(
                    db,
                    account,
                    billDtos,
                    todayInSaoPaulo,
                    nowUtc,
                    billMapByPluggyId,
                    cancellationToken).ConfigureAwait(false);

                counters.BillsCreated += billCounters.Created;
                counters.BillsUpdated += billCounters.Updated;
            }

            var hasAnyExistingTransactions = await db.Transactions
                .AnyAsync(x => x.AccountId == account.Id, cancellationToken)
                .ConfigureAwait(false);

            DateOnly? fromDate = fullHistory || !hasAnyExistingTransactions
                ? null
                : todayInSaoPaulo.AddDays(-lookbackDays);

            var transactionDtos = await pluggyClient
                .GetTransactionsAsync(accountDto.Id, fromDate, cancellationToken)
                .ConfigureAwait(false);

            var txCounters = await UpsertTransactionsAsync(
                db,
                account,
                transactionDtos,
                billMapByPluggyId,
                fromDate,
                todayInSaoPaulo,
                lookbackDays,
                nowUtc,
                cancellationToken).ConfigureAwait(false);

            counters.TransactionsCreated += txCounters.Created;
            counters.TransactionsUpdated += txCounters.Updated;

            // Update bill paid/reverted status using 1:1 payment allocation
            if (billDtos.Count > 0)
            {
                counters.BillsUpdated += await RefreshPaidBillsFromTransactionsAsync(
                    db,
                    account,
                    todayInSaoPaulo,
                    nowUtc,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return counters;
    }

    private static async Task<Account> UpsertAccountAsync(
        ParabellumDbContext db,
        Connection connection,
        PluggyAccountDto dto,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var accountType = PluggyRecordMapper.MapAccountType(dto.Type, dto.Subtype);
        var closingDay = dto.CreditData?.BalanceCloseDate is { } closeDate ? (short?)closeDate.Day : null;
        var dueDay = dto.CreditData?.BalanceDueDate is { } dueDate ? (short?)dueDate.Day : null;

        var account = await db.Accounts
            .FirstOrDefaultAsync(x => x.PluggyAccountId == dto.Id, cancellationToken)
            .ConfigureAwait(false);

        if (account is null)
        {
            account = new Account
            {
                ConnectionId = connection.Id,
                PluggyAccountId = dto.Id,
                AccountType = accountType,
                Subtype = dto.Subtype,
                Name = dto.Name,
                InstitutionName = connection.ConnectorName,
                Balance = dto.Balance,
                CreditLimit = dto.CreditData?.CreditLimit,
                AvailableCreditLimit = dto.CreditData?.AvailableCreditLimit,
                CurrencyCode = dto.CurrencyCode,
                LastFourDigits = dto.LastFourDigits,
                ClosingDay = closingDay,
                DueDay = dueDay,
                CurrentBalanceCloseDate = dto.CreditData?.BalanceCloseDate,
                CurrentBalanceDueDate = dto.CreditData?.BalanceDueDate,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            db.Accounts.Add(account);
        }
        else
        {
            account.ConnectionId = connection.Id;
            account.AccountType = accountType;
            account.Subtype = dto.Subtype;
            account.Name = dto.Name;
            account.InstitutionName = connection.ConnectorName;
            account.Balance = dto.Balance;
            account.CreditLimit = dto.CreditData?.CreditLimit ?? account.CreditLimit;
            account.AvailableCreditLimit = dto.CreditData?.AvailableCreditLimit ?? account.AvailableCreditLimit;
            account.CurrencyCode = dto.CurrencyCode;
            account.LastFourDigits = dto.LastFourDigits ?? account.LastFourDigits;
            account.ClosingDay = closingDay ?? account.ClosingDay;
            account.DueDay = dueDay ?? account.DueDay;
            account.CurrentBalanceCloseDate = dto.CreditData?.BalanceCloseDate ?? account.CurrentBalanceCloseDate;
            account.CurrentBalanceDueDate = dto.CreditData?.BalanceDueDate ?? account.CurrentBalanceDueDate;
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
        Dictionary<string, Bill> billMapByPluggyId,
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
            var status = PluggyRecordMapper.DetermineBillStatus(
                dto,
                account.CurrentBalanceDueDate,
                account.Balance,
                hasPaymentMatched: false,
                todayInSaoPaulo);

            if (!existingBills.TryGetValue(dto.Id, out var bill))
            {
                bill = new Bill
                {
                    AccountId = account.Id,
                    PluggyBillId = dto.Id,
                    TotalAmount = dto.TotalAmount,
                    MinimumPaymentAmount = dto.MinimumPaymentAmount,
                    CurrencyCode = dto.CurrencyCode,
                    ClosingDate = dto.ClosingDate,
                    DueDate = dto.DueDate,
                    Status = status,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };
                db.Bills.Add(bill);
                existingBills[dto.Id] = bill;
                created++;
            }
            else if (bill.TotalAmount != dto.TotalAmount ||
                     bill.MinimumPaymentAmount != dto.MinimumPaymentAmount ||
                     bill.ClosingDate != dto.ClosingDate ||
                     bill.DueDate != dto.DueDate ||
                     (!string.Equals(bill.Status, "paid", StringComparison.OrdinalIgnoreCase) && bill.Status != status))
            {
                bill.TotalAmount = dto.TotalAmount;
                bill.MinimumPaymentAmount = dto.MinimumPaymentAmount;
                bill.CurrencyCode = dto.CurrencyCode;
                bill.ClosingDate = dto.ClosingDate;
                bill.DueDate = dto.DueDate;
                if (!string.Equals(bill.Status, "paid", StringComparison.OrdinalIgnoreCase))
                {
                    bill.Status = status;
                }

                bill.UpdatedAtUtc = nowUtc;
                updated++;
            }

            billMapByPluggyId[dto.Id] = bill;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return (created, updated);
    }

    private async Task<(int Created, int Updated)> UpsertTransactionsAsync(
        ParabellumDbContext db,
        Account account,
        IReadOnlyList<PluggyTransactionDto> incomingDtos,
        Dictionary<string, Bill> billMapByPluggyId,
        DateOnly? windowFromDate,
        DateOnly todayInSaoPaulo,
        int lookbackDays,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        _ = lookbackDays;
        var incomingPluggyIds = incomingDtos
            .Select(x => x.Id)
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
            var businessDate = BrazilTime.ToBusinessDate(dto.OccurredAt);
            var signedAmount = PluggyRecordMapper.NormalizeSignedAmount(account.AccountType, dto.Amount, dto.Type);
            var normalizedMerchant = TransactionFingerprint.NormalizeMerchant(
                dto.MerchantName ?? dto.MerchantBusinessName,
                dto.Description);
            var dedupHash = TransactionFingerprint.ComputeDedupHash(
                account.Id,
                signedAmount,
                normalizedMerchant,
                dto.Description);
            var status = PluggyRecordMapper.MapTransactionStatus(dto.Status);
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
                billMapByPluggyId.TryGetValue(dto.CreditCardMetadata.BillId, out var linkedBill))
            {
                resolvedBillId = linkedBill.Id;
            }

            if (!existingByPluggyId.TryGetValue(dto.Id, out var target) &&
                string.Equals(status, "posted", StringComparison.OrdinalIgnoreCase))
            {
                target = TryFindPendingFallbackMatch(unmatchedPendingCandidates, dedupHash, signedAmount, normalizedMerchant, businessDate);
                if (target is not null)
                {
                    unmatchedPendingCandidates.Remove(target);
                    existingByPluggyId.Remove(target.PluggyTransactionId);
                    existingByPluggyId[dto.Id] = target;
                }
            }

            if (target is null)
            {
                var (categoryName, categorySource) = PluggyRecordMapper.ResolvePluggyCategory(dto.Category);
                var entity = new Transaction
                {
                    AccountId = account.Id,
                    BillId = resolvedBillId,
                    PluggyTransactionId = dto.Id,
                    DedupHash = dedupHash,
                    BusinessDate = businessDate,
                    OccurredAtUtc = dto.OccurredAt.ToUniversalTime(),
                    OriginalDescription = dto.Description,
                    NormalizedMerchant = normalizedMerchant,
                    SignedAmount = signedAmount,
                    CurrencyCode = dto.CurrencyCode,
                    PluggyCategory = dto.Category,
                    FinalCategoryName = categoryName,
                    CategorySource = categorySource,
                    FlowType = flowType,
                    Status = status,
                    InstallmentCurrent = installmentCurrent,
                    InstallmentTotal = installmentTotal,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                };

                db.Transactions.Add(entity);
                existingByPluggyId[dto.Id] = entity;
                created++;
                continue;
            }

            if (ApplyTransactionUpdatesIfChanged(
                    target,
                    dto,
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

    private static Transaction? TryFindPendingFallbackMatch(
        List<Transaction> pendingCandidates,
        string incomingDedupHash,
        decimal signedAmount,
        string normalizedMerchant,
        DateOnly incomingBusinessDate)
    {
        return pendingCandidates
            .Where(candidate =>
                Math.Abs(incomingBusinessDate.DayNumber - candidate.BusinessDate.DayNumber) <= 3 &&
                (string.Equals(candidate.DedupHash, incomingDedupHash, StringComparison.Ordinal) ||
                 (candidate.SignedAmount == signedAmount &&
                  string.Equals(candidate.NormalizedMerchant, normalizedMerchant, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(candidate => Math.Abs(incomingBusinessDate.DayNumber - candidate.BusinessDate.DayNumber))
            .FirstOrDefault();
    }

    private static bool ApplyTransactionUpdatesIfChanged(
        Transaction target,
        PluggyTransactionDto dto,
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

        if (!string.Equals(target.PluggyTransactionId, dto.Id, StringComparison.Ordinal))
        {
            target.PluggyTransactionId = dto.Id;
            changed = true;
        }

        if (resolvedBillId.HasValue && target.BillId != resolvedBillId)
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

        if (!string.Equals(target.OriginalDescription, dto.Description, StringComparison.Ordinal))
        {
            target.OriginalDescription = dto.Description;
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

        if (!string.Equals(target.PluggyCategory, dto.Category, StringComparison.Ordinal))
        {
            target.PluggyCategory = dto.Category;
            changed = true;
        }

        // Never overwrite manual categories chosen in Notion or via CLI, nor YAML rule classifications.
        if (!PluggyRecordMapper.IsManualCategoryProtected(target.CategorySource) &&
            !string.Equals(target.CategorySource, "rule", StringComparison.OrdinalIgnoreCase))
        {
            var (resolvedCategory, resolvedSource) = PluggyRecordMapper.ResolvePluggyCategory(dto.Category);
            if (!string.Equals(target.FinalCategoryName, resolvedCategory, StringComparison.Ordinal) ||
                !string.Equals(target.CategorySource, resolvedSource, StringComparison.Ordinal))
            {
                target.FinalCategoryName = resolvedCategory;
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

            // Allocate each payment to at most one bill: prefer explicit BillId links, then window matches.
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

                if (bill.TotalAmount > 0m && matchedAmount >= bill.TotalAmount * 0.95m)
                {
                    break;
                }
            }

            var hasPaymentMatched = bill.TotalAmount > 0m && matchedAmount >= bill.TotalAmount * 0.95m;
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

        // 1. Unpair previously paired transfers if counterpart vanished, changed status/amount/date, or stopped being eligible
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

        // 2. Pair posted unpaired legs that both exhibit explicit transfer hints (including one-sided internal_transfer legs)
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
        CancellationToken cancellationToken)
    {
        var cutoffUtc = DateTimeOffset.UtcNow.AddDays(-Math.Max(7, retentionDays));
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
        public int AccountsProcessed { get; set; }
        public int BillsCreated { get; set; }
        public int BillsUpdated { get; set; }
        public int TransactionsCreated { get; set; }
        public int TransactionsUpdated { get; set; }
    }
}
