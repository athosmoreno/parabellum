using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Parabellum.Application.Backup;
using Parabellum.Application.Configuration;
using Parabellum.Domain.Entities;
using Parabellum.Infrastructure.Backup;
using Parabellum.Infrastructure.Persistence;
using Parabellum.IntegrationTests.Persistence;
using Testcontainers.PostgreSql;
using Xunit;

namespace Parabellum.IntegrationTests.Backup;

public sealed class BackupRestoreIntegrationTests
{
    [PostgresFact]
    [Trait("Category", "Integration")]
    public async Task BackupAndRestore_ProducesEncryptedDump_AndRestoresIntoDisposablePostgres()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"parabellum-restore-it-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        await using var network = new NetworkBuilder().Build();
        await network.CreateAsync();

        await using var sourceContainer = new PostgreSqlBuilder("postgres:16-alpine")
            .WithNetwork(network)
            .WithNetworkAliases("source-db")
            .Build();
        await using var targetContainer = new PostgreSqlBuilder("postgres:16-alpine")
            .WithNetwork(network)
            .WithNetworkAliases("target-db")
            .Build();

        await Task.WhenAll(sourceContainer.StartAsync(), targetContainer.StartAsync());

        try
        {
            var sourceConnStr = sourceContainer.GetConnectionString();
            var targetConnStr = targetContainer.GetConnectionString();

            var sourceOptions = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseNpgsql(sourceConnStr, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history", "public"))
                .Options;

            var now = new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);
            await using (var sourceDb = new ParabellumDbContext(sourceOptions))
            {
                await sourceDb.Database.MigrateAsync();

                var connection = new Connection
                {
                    PluggyItemId = "item-bk-01",
                    ConnectorName = "Nubank",
                    Status = "UPDATED",
                    LastSyncedAtUtc = now,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                var account = new Account
                {
                    ConnectionId = connection.Id,
                    PluggyAccountId = "acc-bk-01",
                    AccountType = "checking",
                    Name = "Conta Backup",
                    InstitutionName = "Nubank",
                    Balance = 1234.56m,
                    CurrencyCode = "BRL",
                    InitialHistoryCompleted = true,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };
                var tx = new Transaction
                {
                    AccountId = account.Id,
                    PluggyTransactionId = "tx-bk-01",
                    DedupHash = "hash-bk-01",
                    BusinessDate = new DateOnly(2026, 12, 13),
                    OccurredAtUtc = now,
                    OriginalDescription = "SUPERMERCADO BACKUP",
                    NormalizedMerchant = "Supermercado Backup",
                    SignedAmount = -250.75m,
                    CurrencyCode = "BRL",
                    FinalCategoryName = "Mercado",
                    CategorySource = "pluggy",
                    FlowType = "expense",
                    Status = "posted",
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now
                };

                sourceDb.Connections.Add(connection);
                sourceDb.Accounts.Add(account);
                sourceDb.Transactions.Add(tx);
                await sourceDb.SaveChangesAsync();
            }

            var hasNativeTools = AreHostToolsAvailable("pg_dump", "psql", "age", "age-keygen");
            if (!hasNativeTools)
            {
                // Install age inside the alpine Postgres container so real pg_dump + age execute when host lacks native binaries (e.g. Windows dev)
                var apkInstall = await sourceContainer.ExecAsync(["apk", "add", "--no-cache", "age"]);
                Assert.Equal(0, apkInstall.ExitCode);
            }

            IExternalProcessRunner runner = hasNativeTools
                ? new SystemProcessRunner()
                : new ContainerBackedProcessRunner(sourceContainer);

            // Generate ephemeral age keypair
            var keyFile = Path.Combine(tempDir, "age-identity.txt");
            using (var keyOut = new MemoryStream())
            {
                var keyGenRes = await runner.RunAsync(
                    new ExternalProcessSpec("age-keygen", [], new Dictionary<string, string?>()),
                    standardInput: null,
                    keyOut,
                    CancellationToken.None);
                Assert.Equal(0, keyGenRes.ExitCode);
                await File.WriteAllBytesAsync(keyFile, keyOut.ToArray());
            }

            var keyLines = await File.ReadAllLinesAsync(keyFile);
            var publicKey = keyLines
                .First(l => l.StartsWith("# public key:", StringComparison.Ordinal))
                .Split(':', 2)[1]
                .Trim();

            var backupService = new PostgresBackupService(
                Options.Create(new DatabaseOptions { DirectConnectionString = sourceConnStr }),
                Options.Create(new BackupOptions
                {
                    OutputDirectory = tempDir,
                    EncryptionTool = "age",
                    AgePublicKey = publicKey
                }),
                runner,
                TimeProvider.System,
                NullLogger<PostgresBackupService>.Instance);

            var backupResult = await backupService.CreateBackupAsync(new BackupRequest());
            Assert.True(File.Exists(backupResult.FilePath));
            Assert.True(backupResult.SizeBytes > 0);

            // Verify file is actually age-encrypted (not plain SQL and not raw gzip)
            var encryptedBytes = await File.ReadAllBytesAsync(backupResult.FilePath);
            var headerText = Encoding.ASCII.GetString(encryptedBytes, 0, Math.Min(encryptedBytes.Length, 32));
            Assert.StartsWith("age-encryption.org/v1", headerText, StringComparison.Ordinal);

            // Decrypt with age -d (using identity via stdin? No: identity file passed in container/host, ciphertext via stdin)
            var decryptedGzPath = Path.Combine(tempDir, "restored.sql.gz");
            var identityText = await File.ReadAllTextAsync(keyFile);

            await using (var encStream = File.OpenRead(backupResult.FilePath))
            await using (var decGzStream = File.Create(decryptedGzPath))
            {
                ExternalProcessResult decResult;
                if (hasNativeTools)
                {
                    decResult = await runner.RunAsync(
                        new ExternalProcessSpec("age", ["-d", "-i", keyFile], new Dictionary<string, string?>()),
                        encStream,
                        decGzStream,
                        CancellationToken.None);
                }
                else
                {
                    await sourceContainer.CopyAsync(Encoding.UTF8.GetBytes(identityText), "/tmp/age-key.txt");
                    decResult = await runner.RunAsync(
                        new ExternalProcessSpec("age", ["-d", "-i", "/tmp/age-key.txt"], new Dictionary<string, string?>()),
                        encStream,
                        decGzStream,
                        CancellationToken.None);
                }

                Assert.True(decResult.ExitCode == 0, $"age -d failed: {decResult.StandardError}");
            }

            // Decompress gzip into plain SQL
            var restoredSqlPath = Path.Combine(tempDir, "restored.sql");
            await using (var gzIn = File.OpenRead(decryptedGzPath))
            await using (var gzip = new GZipStream(gzIn, CompressionMode.Decompress))
            await using (var sqlOut = File.Create(restoredSqlPath))
            {
                await gzip.CopyToAsync(sqlOut);
            }

            // Prepare empty disposable target database (create cluster role referenced by RLS policies and clear default empty public schema)
            await using (var prepConn = new NpgsqlConnection(targetConnStr))
            {
                await prepConn.OpenAsync();
                await using var prepCmd = new NpgsqlCommand("""
                    CREATE ROLE parabellum_worker NOLOGIN NOBYPASSRLS;
                    DROP SCHEMA IF EXISTS public;
                    """, prepConn);
                await prepCmd.ExecuteNonQueryAsync();
            }

            // Restore into empty disposable Target Postgres container via psql
            var targetEnv = PostgresBackupService.BuildPgEnvironment(targetConnStr);
            if (!hasNativeTools)
            {
                var mutableEnv = new Dictionary<string, string?>(targetEnv, StringComparer.Ordinal)
                {
                    ["PGHOST"] = "target-db",
                    ["PGPORT"] = "5432"
                };
                targetEnv = mutableEnv;
            }

            await using (var sqlIn = File.OpenRead(restoredSqlPath))
            await using (var psqlOut = new MemoryStream())
            {
                var restoreResult = await runner.RunAsync(
                    new ExternalProcessSpec("psql", ["-v", "ON_ERROR_STOP=1"], targetEnv),
                    sqlIn,
                    psqlOut,
                    CancellationToken.None);

                Assert.True(restoreResult.ExitCode == 0, $"psql restore failed: {restoreResult.StandardError}");
            }

            // Verify Target database has exact restored rows and view aggregates
            var targetOptions = new DbContextOptionsBuilder<ParabellumDbContext>()
                .UseNpgsql(targetConnStr)
                .Options;

            await using var targetDb = new ParabellumDbContext(targetOptions);
            var restoredConn = await targetDb.Connections.SingleAsync();
            var restoredAcc = await targetDb.Accounts.SingleAsync();
            var restoredTx = await targetDb.Transactions.SingleAsync();

            Assert.Equal("item-bk-01", restoredConn.PluggyItemId);
            Assert.Equal("acc-bk-01", restoredAcc.PluggyAccountId);
            Assert.Equal(1234.56m, restoredAcc.Balance);
            Assert.Equal("tx-bk-01", restoredTx.PluggyTransactionId);
            Assert.Equal(-250.75m, restoredTx.SignedAmount);

            await using var targetSqlConn = new NpgsqlConnection(targetConnStr);
            await targetSqlConn.OpenAsync();
            await using var viewCmd = new NpgsqlCommand("SELECT total_expenses FROM public.v_monthly_cashflow_summary WHERE year_month = '2026-12';", targetSqlConn);
            var totalExpenses = Convert.ToDecimal(await viewCmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(250.75m, totalExpenses);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static bool AreHostToolsAvailable(params string[] tools)
    {
        foreach (var tool in tools)
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = tool,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                if (proc is null)
                {
                    return false;
                }

                var output = proc.StandardOutput.ReadToEnd();
                if (!proc.WaitForExit(2000) || proc.ExitCode != 0)
                {
                    return false;
                }

                // Match container major version (postgres:16-alpine) because pg_dump 17+ emits
                // server GUCs (e.g. transaction_timeout) rejected by PostgreSQL 16 during restore.
                if (string.Equals(tool, "pg_dump", StringComparison.Ordinal) &&
                    !output.Contains(" 16.", StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch
            {
                return false;
            }
        }

        return true;
    }

    private sealed class ContainerBackedProcessRunner(IContainer container) : IExternalProcessRunner
    {
        public async Task<ExternalProcessResult> RunAsync(
            ExternalProcessSpec spec,
            Stream? standardInput,
            Stream standardOutput,
            CancellationToken cancellationToken)
        {
            var args = new List<string> { "exec", "-i" };
            foreach (var kvp in spec.EnvironmentVariables)
            {
                var value = kvp.Value ?? string.Empty;
                if (kvp.Key == "PGHOST" && (value is "localhost" or "127.0.0.1"))
                {
                    value = "127.0.0.1";
                }
                else if (kvp.Key == "PGPORT" && spec.EnvironmentVariables.TryGetValue("PGHOST", out var host) && host is "localhost" or "127.0.0.1")
                {
                    value = "5432";
                }

                args.Add("-e");
                args.Add($"{kvp.Key}={value}");
            }

            args.Add(container.Id);
            args.Add(spec.FileName);
            args.AddRange(spec.Arguments);

            var startInfo = new ProcessStartInfo
            {
                FileName = "docker",
                RedirectStandardInput = standardInput is not null,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var arg in args)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start docker exec.");

            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdoutTask = process.StandardOutput.BaseStream.CopyToAsync(standardOutput, cancellationToken);
            var stdinTask = standardInput is not null
                ? CopyAndCloseStdinAsync(standardInput, process.StandardInput.BaseStream, cancellationToken)
                : Task.CompletedTask;

            await Task.WhenAll(stdinTask, stdoutTask, stderrTask, process.WaitForExitAsync(cancellationToken))
                .ConfigureAwait(false);

            return new ExternalProcessResult(process.ExitCode, await stderrTask.ConfigureAwait(false));
        }

        private static async Task CopyAndCloseStdinAsync(Stream source, Stream destination, CancellationToken ct)
        {
            await using (destination.ConfigureAwait(false))
            {
                await source.CopyToAsync(destination, ct).ConfigureAwait(false);
            }
        }
    }
}
