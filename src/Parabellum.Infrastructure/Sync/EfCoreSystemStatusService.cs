using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;
using Parabellum.Infrastructure.Persistence;

namespace Parabellum.Infrastructure.Sync;

public sealed class EfCoreSystemStatusService(
    IDbContextFactory<ParabellumDbContext> dbContextFactory,
    TimeProvider timeProvider,
    ILogger<EfCoreSystemStatusService> logger) : ISystemStatusService
{
    public const long SupabaseFreePlanDatabaseQuotaBytes = 500L * 1024L * 1024L;

    public async Task<SystemStatusReport> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var nowUtc = timeProvider.GetUtcNow();
        var todayInSaoPaulo = BrazilTime.ToBusinessDate(nowUtc);

        var connections = await db.Connections
            .Include(x => x.Accounts)
            .OrderBy(x => x.ConnectorName)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var connectionItems = connections
            .Select(c => new ConnectionStatusItem(
                MaskedItemId: SensitiveDataRedactor.MaskIdentifier(c.PluggyItemId),
                ConnectorName: c.ConnectorName,
                Status: c.Status,
                ExecutionStatus: c.ExecutionStatus,
                LastPluggyUpdatedAtUtc: c.LastPluggyUpdatedAtUtc,
                LastSyncedAtUtc: c.LastSyncedAtUtc,
                ConsentExpiresAtUtc: c.ConsentExpiresAtUtc,
                DaysUntilConsentExpiry: PluggyRecordMapper.CalculateDaysUntilConsentExpiry(c.ConsentExpiresAtUtc, todayInSaoPaulo),
                AccountsCount: c.Accounts.Count,
                LastErrorCode: c.LastErrorCode))
            .ToList();

        var totalAccounts = await db.Accounts.CountAsync(cancellationToken).ConfigureAwait(false);
        var totalBills = await db.Bills.CountAsync(cancellationToken).ConfigureAwait(false);
        var totalTransactions = await db.Transactions.CountAsync(cancellationToken).ConfigureAwait(false);

        var lastSync = await db.SyncRuns
            .OrderByDescending(x => x.StartedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var lastSuccessfulSync = await db.SyncRuns
            .Where(x => x.Status == "succeeded" || x.Status == "partial")
            .OrderByDescending(x => x.FinishedAtUtc)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var dbSizeBytes = await TryMeasurePostgresSizeBytesAsync(db, cancellationToken).ConfigureAwait(false);
        double? quotaPercent = null;
        if (dbSizeBytes.HasValue)
        {
            ParabellumDiagnostics.RecordDatabaseSizeBytes(dbSizeBytes.Value);
            quotaPercent = Math.Round((double)dbSizeBytes.Value / SupabaseFreePlanDatabaseQuotaBytes * 100d, 2);
        }

        return new SystemStatusReport(
            GeneratedAtUtc: nowUtc,
            Connections: connectionItems,
            TotalAccounts: totalAccounts,
            TotalBills: totalBills,
            TotalTransactions: totalTransactions,
            LastSuccessfulSyncAtUtc: lastSuccessfulSync?.FinishedAtUtc,
            LastSyncStatus: lastSync?.Status,
            DatabaseSizeBytes: dbSizeBytes,
            DatabaseFreeTierUsagePercent: quotaPercent);
    }

    private async Task<long?> TryMeasurePostgresSizeBytesAsync(
        ParabellumDbContext db,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational())
        {
            return null;
        }

        try
        {
            var connection = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT pg_database_size(current_database())::bigint;";
                var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return scalar is null or DBNull ? null : Convert.ToInt64(scalar, System.Globalization.CultureInfo.InvariantCulture);
            }
            finally
            {
                await db.Database.CloseConnectionAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not measure PostgreSQL database size.");
            return null;
        }
    }
}
