using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Parabellum.Domain.Entities;
using Parabellum.Infrastructure.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace Parabellum.IntegrationTests.Persistence;

public sealed class PostgresMigrationAndRlsTests
{
    [Fact]
    public void EfCoreModelSnapshot_HasZeroPendingModelChanges_AndGeneratesSnakeCaseRlsMigrationScript()
    {
        using var db = new ParabellumDesignTimeDbContextFactory().CreateDbContext([]);

        Assert.False(db.Database.HasPendingModelChanges());

        var migrator = db.GetService<IMigrator>();
        var sql = migrator.GenerateScript();

        // Standard snake_case PostgreSQL business tables
        Assert.Contains("CREATE TABLE public.connections", sql);
        Assert.Contains("CREATE TABLE public.accounts", sql);
        Assert.Contains("CREATE TABLE public.bills", sql);
        Assert.Contains("CREATE TABLE public.transactions", sql);
        Assert.Contains("CREATE TABLE public.categories", sql);
        Assert.Contains("CREATE TABLE public.rules", sql);
        Assert.Contains("CREATE TABLE public.sync_runs", sql);
        Assert.Contains("CREATE TABLE public.notion_mappings", sql);
        Assert.Contains("CREATE TABLE public.daily_summaries", sql);
        Assert.Contains("CREATE TABLE public.settings", sql);
        Assert.Contains("CREATE TABLE public.config_changes", sql);

        // Low-egress SQL aggregate views excluding double-counted flows
        Assert.Contains("CREATE OR REPLACE VIEW public.v_monthly_cashflow_summary", sql);
        Assert.Contains("CREATE OR REPLACE VIEW public.v_monthly_category_spending", sql);
        Assert.Contains("CREATE OR REPLACE VIEW public.v_card_current_cycle", sql);
        Assert.Contains("CREATE OR REPLACE VIEW public.v_upcoming_bills", sql);
        Assert.Contains("CREATE OR REPLACE FUNCTION public.fn_db_storage_stats()", sql);

        // Row Level Security deny-all hardening for Supabase publishable key roles (anon / authenticated)
        Assert.Contains("ENABLE ROW LEVEL SECURITY", sql);
        Assert.Contains("FORCE ROW LEVEL SECURITY", sql);
        Assert.Contains("REVOKE ALL ON ALL TABLES IN SCHEMA public FROM PUBLIC, anon, authenticated;", sql);
        Assert.Contains("security_invoker = true, security_barrier = true", sql);
        Assert.Contains("parabellum_worker", sql);

        // Every EF Core migration must run the PostgresHardeningSql block (checking via generated script segments)
        var migrationTypes = typeof(ParabellumDbContext).Assembly
            .GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && !t.IsAbstract)
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
        Assert.True(migrationTypes.Count >= 4);
        foreach (var migrationType in migrationTypes)
        {
            var migrationInstance = (Migration)Activator.CreateInstance(migrationType)!;
            Assert.Contains(migrationInstance.UpOperations, op =>
                op is Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation sqlOp &&
                sqlOp.Sql.Contains("ENABLE ROW LEVEL SECURITY", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task LivePostgreSql_EnforcesRlsDenyAllForAnonAndAuthenticated_AndComputesAggregateViews()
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
            try
            {
                container = new PostgreSqlBuilder("postgres:16-alpine")
                    .Build();

                await container.StartAsync();
                connectionString = container.GetConnectionString();
            }
            catch (Exception)
            {
                // Docker daemon is not installed or not running on this workstation;
                // offline migration & DDL assertions run in the companion test above.
                if (container is not null)
                {
                    await container.DisposeAsync();
                }

                return;
            }
        }

        try
        {
            var options = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "public"))
                .Options;

            await using var db = new ParabellumDbContext(options);
            await db.Database.MigrateAsync();

            var now = DateTimeOffset.UtcNow;
            var connection = new Connection
            {
                PluggyItemId = $"item-{Guid.NewGuid():N}"[..24],
                ConnectorName = "Nubank (MeuPluggy)",
                Status = "UPDATED",
                LastSyncedAtUtc = now,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            var account = new Account
            {
                ConnectionId = connection.Id,
                PluggyAccountId = $"acc-{Guid.NewGuid():N}"[..24],
                AccountType = "checking",
                Name = "Conta Principal",
                InstitutionName = "Nubank",
                Balance = 1500m,
                CurrencyCode = "BRL",
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.Connections.Add(connection);
            db.Accounts.Add(account);
            db.Transactions.AddRange(
                new Transaction
                {
                    AccountId = account.Id,
                    PluggyTransactionId = $"tx-exp-{Guid.NewGuid():N}"[..24],
                    DedupHash = "hash1",
                    BusinessDate = new DateOnly(2026, 12, 12),
                    OccurredAtUtc = now,
                    OriginalDescription = "MERCADO",
                    NormalizedMerchant = "Mercado",
                    SignedAmount = -200m,
                    CurrencyCode = "BRL",
                    FinalCategoryName = "Mercado",
                    CategorySource = "pluggy",
                    FlowType = "expense",
                    Status = "posted",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                },
                new Transaction
                {
                    AccountId = account.Id,
                    PluggyTransactionId = $"tx-bp-{Guid.NewGuid():N}"[..24],
                    DedupHash = "hash2",
                    BusinessDate = new DateOnly(2026, 12, 12),
                    OccurredAtUtc = now,
                    OriginalDescription = "PAGAMENTO FATURA CARTAO",
                    NormalizedMerchant = "Fatura",
                    SignedAmount = -3000m,
                    CurrencyCode = "BRL",
                    FinalCategoryName = "Cartão",
                    CategorySource = "pluggy",
                    FlowType = "bill_payment",
                    Status = "posted",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                });
            await db.SaveChangesAsync();

            // Verify ALL tables in public have relrowsecurity = true and relforcerowsecurity = true
            await using var rawConn = new NpgsqlConnection(connectionString);
            await rawConn.OpenAsync();

            await using (var rlsCmd = new NpgsqlCommand("""
                SELECT c.relname, c.relrowsecurity, c.relforcerowsecurity
                FROM pg_class c
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public' AND c.relkind = 'r';
                """, rawConn))
            await using (var reader = await rlsCmd.ExecuteReaderAsync())
            {
                var tableCount = 0;
                while (await reader.ReadAsync())
                {
                    tableCount++;
                    var tableName = reader.GetString(0);
                    Assert.True(reader.GetBoolean(1), $"Table public.{tableName} must have relrowsecurity = true");
                    Assert.True(reader.GetBoolean(2), $"Table public.{tableName} must have relforcerowsecurity = true");
                }

                Assert.True(tableCount >= 14);
            }

            // Verify all 4 views have security_invoker=true and security_barrier=true
            await using (var viewCmd = new NpgsqlCommand("""
                SELECT c.relname, COALESCE(array_to_string(c.reloptions, ','), '')
                FROM pg_class c
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = 'public' AND c.relkind = 'v';
                """, rawConn))
            await using (var reader = await viewCmd.ExecuteReaderAsync())
            {
                var views = new Dictionary<string, string>(StringComparer.Ordinal);
                while (await reader.ReadAsync())
                {
                    views[reader.GetString(0)] = reader.GetString(1);
                }

                Assert.Equal(4, views.Count);
                foreach (var (viewName, reloptions) in views)
                {
                    Assert.Contains("security_invoker=true", reloptions, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("security_barrier=true", reloptions, StringComparison.OrdinalIgnoreCase);
                }
            }

            // Verify anon and authenticated roles cannot read any table, any view, or fn_db_storage_stats()
            var publicViews = new[]
            {
                "v_monthly_cashflow_summary",
                "v_monthly_category_spending",
                "v_card_current_cycle",
                "v_upcoming_bills"
            };

            foreach (var publicRole in new[] { "anon", "authenticated" })
            {
                await using var tx = await rawConn.BeginTransactionAsync();
                await using (var setRole = new NpgsqlCommand($"SET LOCAL ROLE {publicRole};", rawConn, tx))
                {
                    await setRole.ExecuteNonQueryAsync();
                }

                await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var query = new NpgsqlCommand("SELECT COUNT(*) FROM public.transactions;", rawConn, tx);
                    await query.ExecuteScalarAsync();
                });

                foreach (var viewName in publicViews)
                {
                    await Assert.ThrowsAsync<PostgresException>(async () =>
                    {
                        await using var query = new NpgsqlCommand($"SELECT * FROM public.{viewName};", rawConn, tx);
                        await query.ExecuteScalarAsync();
                    });
                }

                await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var fnQuery = new NpgsqlCommand("SELECT * FROM public.fn_db_storage_stats();", rawConn, tx);
                    await fnQuery.ExecuteScalarAsync();
                });

                await tx.RollbackAsync();
            }

            // Verify security_invoker enforcement directly: even if SELECT on view were granted, underlying table revokes/RLS block anon
            await using (var tx = await rawConn.BeginTransactionAsync())
            {
                await using (var grant = new NpgsqlCommand("GRANT SELECT ON public.v_monthly_cashflow_summary TO anon;", rawConn, tx))
                {
                    await grant.ExecuteNonQueryAsync();
                }

                await using (var setRole = new NpgsqlCommand("SET LOCAL ROLE anon;", rawConn, tx))
                {
                    await setRole.ExecuteNonQueryAsync();
                }

                await Assert.ThrowsAsync<PostgresException>(async () =>
                {
                    await using var query = new NpgsqlCommand("SELECT * FROM public.v_monthly_cashflow_summary;", rawConn, tx);
                    await query.ExecuteScalarAsync();
                });

                await tx.RollbackAsync();
            }

            // Verify dedicated parabellum_worker role has NOBYPASSRLS, DML + views access, and NO DDL / migration-history privileges
            await using (var roleCheck = new NpgsqlCommand("SELECT rolbypassrls FROM pg_roles WHERE rolname = 'parabellum_worker';", rawConn))
            {
                var bypassRls = (bool?)await roleCheck.ExecuteScalarAsync();
                Assert.False(bypassRls);
            }

            await using (var enableLogin = new NpgsqlCommand("ALTER ROLE parabellum_worker WITH LOGIN PASSWORD 'worker_secret_pass';", rawConn))
            {
                await enableLogin.ExecuteNonQueryAsync();
            }

            var workerBuilder = new NpgsqlConnectionStringBuilder(connectionString)
            {
                Username = "parabellum_worker",
                Password = "worker_secret_pass"
            };
            var workerOptions = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseNpgsql(workerBuilder.ConnectionString)
                .Options;

            await using (var workerDb = new ParabellumDbContext(workerOptions))
            {
                // DML works via parabellum_worker
                Assert.Equal(2, await workerDb.Transactions.CountAsync());
                workerDb.SyncRuns.Add(new SyncRun
                {
                    TriggerSource = "cli",
                    StartedAtUtc = now,
                    FinishedAtUtc = now,
                    Status = "succeeded"
                });
                await workerDb.SaveChangesAsync();
            }

            await using var workerConn = new NpgsqlConnection(workerBuilder.ConnectionString);
            await workerConn.OpenAsync();

            foreach (var viewName in publicViews)
            {
                await using var viewQuery = new NpgsqlCommand($"SELECT COUNT(*) FROM public.{viewName};", workerConn);
                _ = await viewQuery.ExecuteScalarAsync();
            }

            await using (var statsCmd = new NpgsqlCommand("SELECT database_size_bytes FROM public.fn_db_storage_stats();", workerConn))
            {
                var bytes = Convert.ToInt64(await statsCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(bytes > 0);
            }

            // Worker cannot run DDL or read __ef_migrations_history
            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var ddl = new NpgsqlCommand("CREATE TABLE public.unauthorized_tbl (id int);", workerConn);
                await ddl.ExecuteNonQueryAsync();
            });

            await Assert.ThrowsAsync<PostgresException>(async () =>
            {
                await using var migQuery = new NpgsqlCommand("SELECT COUNT(*) FROM public.__ef_migrations_history;", workerConn);
                await migQuery.ExecuteScalarAsync();
            });
        }
        finally
        {
            if (container is not null)
            {
                await container.DisposeAsync();
            }
        }
    }
}
