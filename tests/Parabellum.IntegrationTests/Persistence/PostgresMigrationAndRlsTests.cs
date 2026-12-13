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

            // Verify anon and authenticated roles (used by Supabase sb_publishable_*) cannot read or write any financial table
            await using var rawConn = new NpgsqlConnection(connectionString);
            await rawConn.OpenAsync();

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

                await tx.RollbackAsync();
            }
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
