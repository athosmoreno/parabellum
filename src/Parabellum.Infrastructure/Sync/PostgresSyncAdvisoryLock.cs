using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Parabellum.Infrastructure.Persistence;

namespace Parabellum.Infrastructure.Sync;

internal sealed class PostgresSyncAdvisoryLock : IAsyncDisposable
{
    public const long SyncLockKey = 7_421_903_118_542L;

    private readonly NpgsqlConnection? _connection;
    private readonly bool _acquired;

    private PostgresSyncAdvisoryLock(NpgsqlConnection? connection, bool acquired)
    {
        _connection = connection;
        _acquired = acquired;
    }

    public bool Acquired => _acquired;

    public static async Task<PostgresSyncAdvisoryLock> TryAcquireAsync(
        IDbContextFactory<ParabellumDbContext> dbContextFactory,
        CancellationToken cancellationToken)
    {
        await using var probe = await dbContextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (!probe.Database.IsNpgsql())
        {
            // Non-relational test providers (EF Core InMemory) do not support advisory locks.
            return new PostgresSyncAdvisoryLock(connection: null, acquired: true);
        }

        var connectionString = probe.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new PostgresSyncAdvisoryLock(connection: null, acquired: true);
        }

        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@lockKey);";
            command.Parameters.AddWithValue("lockKey", SyncLockKey);

            var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            var acquired = result is true;

            if (!acquired)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                return new PostgresSyncAdvisoryLock(connection: null, acquired: false);
            }

            return new PostgresSyncAdvisoryLock(connection, acquired: true);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is null)
        {
            return;
        }

        try
        {
            if (_acquired && _connection.State == ConnectionState.Open)
            {
                await using var command = _connection.CreateCommand();
                command.CommandText = "SELECT pg_advisory_unlock(@lockKey);";
                command.Parameters.AddWithValue("lockKey", SyncLockKey);
                await command.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Session-scoped advisory locks are released automatically when the connection closes.
        }
        finally
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}
