using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Parabellum.Application.Backup;
using Parabellum.Application.Configuration;
using Parabellum.Host.Cli;
using Parabellum.Infrastructure.Backup;
using Xunit;

namespace Parabellum.UnitTests.Backup;

public sealed class BackupServiceAndCliTests
{
    [Fact]
    public async Task BackupService_PassesPasswordViaEnvironmentOnly_CreatesEncryptedFile_AndComputesSha256()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"parabellum-bk-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var runner = new FakeProcessRunner();
            var fixedNow = new DateTimeOffset(2026, 12, 13, 19, 30, 0, TimeSpan.Zero);
            var service = new PostgresBackupService(
                Options.Create(new DatabaseOptions
                {
                    DirectConnectionString = "Host=db.example.supabase.co;Port=5432;Database=postgres;Username=postgres;Password=super-secret-db-pass;SSL Mode=Require"
                }),
                Options.Create(new BackupOptions
                {
                    OutputDirectory = tempDir,
                    EncryptionTool = "age",
                    AgePublicKey = "age1testrecipientkey000000000000000000000000000000000000000"
                }),
                runner,
                new FixedTimeProvider(fixedNow),
                NullLogger<PostgresBackupService>.Instance);

            var result = await service.CreateBackupAsync(new BackupRequest());

            Assert.Equal("age", result.EncryptionTool);
            Assert.EndsWith("parabellum-backup-20261213-193000Z.sql.gz.age", result.FilePath, StringComparison.Ordinal);
            Assert.True(File.Exists(result.FilePath));
            Assert.Equal(64, result.Sha256Hex.Length);

            Assert.Equal(2, runner.Specs.Count);
            var dumpSpec = runner.Specs[0];
            Assert.Equal("pg_dump", dumpSpec.FileName);
            Assert.DoesNotContain(dumpSpec.Arguments, a => a.Contains("super-secret-db-pass", StringComparison.Ordinal));
            Assert.Equal("super-secret-db-pass", dumpSpec.EnvironmentVariables["PGPASSWORD"]);
            Assert.Equal("require", dumpSpec.EnvironmentVariables["PGSSLMODE"]);

            var ageSpec = runner.Specs[1];
            Assert.Equal("age", ageSpec.FileName);
            Assert.Equal(["-r", "age1testrecipientkey000000000000000000000000000000000000000"], ageSpec.Arguments);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BackupService_SupportsGpgSymmetricEncryption_WithPassphraseFileNotCliArgs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"parabellum-gpg-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var runner = new FakeProcessRunner();
            var service = new PostgresBackupService(
                Options.Create(new DatabaseOptions { ConnectionString = "Host=localhost;Database=parabellum;Username=postgres;Password=pw" }),
                Options.Create(new BackupOptions
                {
                    OutputDirectory = tempDir,
                    EncryptionTool = "gpg",
                    Passphrase = "gpg-passphrase-secret"
                }),
                runner,
                TimeProvider.System,
                NullLogger<PostgresBackupService>.Instance);

            var result = await service.CreateBackupAsync(new BackupRequest());

            Assert.Equal("gpg", result.EncryptionTool);
            Assert.EndsWith(".sql.gz.gpg", result.FilePath, StringComparison.Ordinal);

            var gpgSpec = runner.Specs[1];
            Assert.Equal("gpg", gpgSpec.FileName);
            Assert.Contains("--symmetric", gpgSpec.Arguments);
            Assert.Contains("--passphrase-file", gpgSpec.Arguments);
            Assert.DoesNotContain(gpgSpec.Arguments, a => a.Contains("gpg-passphrase-secret", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task BackupService_ThrowsWhenEncryptionKeyMissing()
    {
        var service = new PostgresBackupService(
            Options.Create(new DatabaseOptions { ConnectionString = "Host=localhost;Database=parabellum" }),
            Options.Create(new BackupOptions { EncryptionTool = "age", AgePublicKey = "" }),
            new FakeProcessRunner(),
            TimeProvider.System,
            NullLogger<PostgresBackupService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateBackupAsync(new BackupRequest()));
    }

    [Fact]
    public async Task CliBackupCommand_ParsesFlagsAndInvokesBackupService()
    {
        var fakeBackup = new FakeBackupService();
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<DatabaseOptions>>(Options.Create(new DatabaseOptions { ConnectionString = "Host=localhost" }));
        services.AddSingleton<IOptions<PluggyOptions>>(Options.Create(new PluggyOptions()));
        services.AddSingleton<IOptions<TelemetryOptions>>(Options.Create(new TelemetryOptions()));
        services.AddSingleton<IDatabaseBackupService>(fakeBackup);

        await using var provider = services.BuildServiceProvider();
        var runner = new CliCommandRunner(provider);

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        var exitCode = await runner.ExecuteAsync(
            ["backup", "--output", "/tmp/out.sql.gz.gpg", "--recipient", "age1xyz", "--gpg"],
            stdout,
            stderr);

        Assert.Equal(CliExitCodes.Success, exitCode);
        Assert.Equal("/tmp/out.sql.gz.gpg", fakeBackup.LastRequest?.OutputPath);
        Assert.Equal("age1xyz", fakeBackup.LastRequest?.AgeRecipientOverride);
        Assert.Equal("gpg", fakeBackup.LastRequest?.EncryptionToolOverride);
        Assert.Contains("Backup Lógico Criptografado Concluído", stdout.ToString());
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeProcessRunner : IExternalProcessRunner
    {
        public List<ExternalProcessSpec> Specs { get; } = [];

        public async Task<ExternalProcessResult> RunAsync(
            ExternalProcessSpec spec,
            Stream? standardInput,
            Stream standardOutput,
            CancellationToken cancellationToken)
        {
            Specs.Add(spec);
            if (standardInput is not null)
            {
                await standardInput.CopyToAsync(Stream.Null, cancellationToken);
            }

            var payload = spec.FileName == "pg_dump"
                ? Encoding.UTF8.GetBytes("-- SQL DUMP\nSELECT 1;\n")
                : Encoding.UTF8.GetBytes("age-encryption.org/v1\n-> encrypted\n");

            await standardOutput.WriteAsync(payload, cancellationToken);
            return new ExternalProcessResult(0, string.Empty);
        }
    }

    private sealed class FakeBackupService : IDatabaseBackupService
    {
        public BackupRequest? LastRequest { get; private set; }

        public Task<BackupExecutionResult> CreateBackupAsync(BackupRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new BackupExecutionResult(
                request.OutputPath ?? "/var/lib/parabellum/backups/test.sql.gz.age",
                1234,
                new string('a', 64),
                request.EncryptionToolOverride ?? "age",
                new DateTimeOffset(2026, 12, 13, 19, 30, 0, TimeSpan.Zero)));
        }
    }
}
