namespace Parabellum.Application.Sync;

public sealed record SyncRequest(
    string TriggerSource,
    bool FullHistory = false);

public sealed record SyncExecutionResult(
    Guid SyncRunId,
    string Status,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset FinishedAtUtc,
    int ItemsProcessed,
    int AccountsProcessed,
    int BillsCreated,
    int BillsUpdated,
    int TransactionsCreated,
    int TransactionsUpdated,
    IReadOnlyList<string> WarningsAndErrors);

public sealed record ConnectionStatusItem(
    string MaskedItemId,
    string ConnectorName,
    string Status,
    string? ExecutionStatus,
    DateTimeOffset? LastPluggyUpdatedAtUtc,
    DateTimeOffset? LastSyncedAtUtc,
    DateTimeOffset? ConsentExpiresAtUtc,
    int? DaysUntilConsentExpiry,
    int AccountsCount,
    string? LastErrorCode);

public sealed record SystemStatusReport(
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<ConnectionStatusItem> Connections,
    int TotalAccounts,
    int TotalBills,
    int TotalTransactions,
    DateTimeOffset? LastSuccessfulSyncAtUtc,
    string? LastSyncStatus,
    long? DatabaseSizeBytes,
    double? DatabaseFreeTierUsagePercent);

public interface IPluggySyncService
{
    Task<SyncExecutionResult> SynchronizeAsync(
        SyncRequest request,
        CancellationToken cancellationToken = default);
}

public interface ISystemStatusService
{
    Task<SystemStatusReport> GetStatusAsync(CancellationToken cancellationToken = default);
}

public sealed class SyncAlreadyRunningException(string message) : Exception(message);
