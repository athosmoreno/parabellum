using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using Parabellum.Application.Backup;
using Parabellum.Application.Configuration;
using Parabellum.Domain.Services;

namespace Parabellum.Infrastructure.Backup;

internal sealed record ExternalProcessSpec(
    string FileName,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string?> EnvironmentVariables);

internal sealed record ExternalProcessResult(
    int ExitCode,
    string StandardError);

internal interface IExternalProcessRunner
{
    Task<ExternalProcessResult> RunAsync(
        ExternalProcessSpec spec,
        Stream? standardInput,
        Stream standardOutput,
        CancellationToken cancellationToken);
}

internal sealed class SystemProcessRunner : IExternalProcessRunner
{
    public async Task<ExternalProcessResult> RunAsync(
        ExternalProcessSpec spec,
        Stream? standardInput,
        Stream standardOutput,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = spec.FileName,
            RedirectStandardInput = standardInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in spec.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var kvp in spec.EnvironmentVariables)
        {
            if (kvp.Value is null)
            {
                startInfo.Environment.Remove(kvp.Key);
            }
            else
            {
                startInfo.Environment[kvp.Key] = kvp.Value;
            }
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start process '{spec.FileName}'.");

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

internal sealed class PostgresBackupService(
    IOptions<DatabaseOptions> databaseOptions,
    IOptions<BackupOptions> backupOptions,
    IExternalProcessRunner processRunner,
    TimeProvider timeProvider,
    ILogger<PostgresBackupService> logger) : IDatabaseBackupService
{
    public async Task<BackupExecutionResult> CreateBackupAsync(
        BackupRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var connectionString = databaseOptions.Value.ResolveMigrationConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Database connection string is not configured. Set Database__DirectConnectionString or Database__ConnectionString.");
        }

        var options = backupOptions.Value;
        var tool = (request.EncryptionToolOverride ?? options.EncryptionTool).Trim().ToLowerInvariant();
        if (tool is not ("age" or "gpg"))
        {
            throw new InvalidOperationException($"Unsupported backup encryption tool '{tool}'. Expected 'age' or 'gpg'.");
        }

        var ageRecipient = request.AgeRecipientOverride ?? options.AgePublicKey;
        if (tool == "age" && string.IsNullOrWhiteSpace(ageRecipient))
        {
            throw new InvalidOperationException(
                "Backup:AgePublicKey (or --recipient) is required when using age encryption.");
        }

        if (tool == "gpg" && string.IsNullOrWhiteSpace(options.Passphrase))
        {
            throw new InvalidOperationException(
                "Backup:Passphrase is required when using GPG symmetric encryption.");
        }

        var createdAtUtc = timeProvider.GetUtcNow();
        var finalPath = ResolveFinalOutputPath(request.OutputPath, options.OutputDirectory, tool, createdAtUtc);
        var parentDir = Path.GetDirectoryName(finalPath)!;
        Directory.CreateDirectory(parentDir);

        var tempEncryptedPath = Path.Combine(parentDir, $".tmp-{Guid.NewGuid():N}.{tool}");
        var tempGzipPath = Path.Combine(parentDir, $".tmp-{Guid.NewGuid():N}.sql.gz");
        string? tempPassphrasePath = null;

        try
        {
            var pgEnv = BuildPgEnvironment(connectionString);
            var dumpSpec = new ExternalProcessSpec(
                FileName: options.PgDumpPath,
                Arguments: ["--format=plain", "--no-owner", "--no-privileges", "--schema=public"],
                EnvironmentVariables: pgEnv);

            await using (var rawGzFile = new FileStream(tempGzipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await using (var gzipStream = new GZipStream(rawGzFile, CompressionLevel.Optimal, leaveOpen: false))
            {
                var dumpResult = await processRunner.RunAsync(dumpSpec, standardInput: null, gzipStream, cancellationToken).ConfigureAwait(false);
                if (dumpResult.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"pg_dump failed with exit code {dumpResult.ExitCode}: {SensitiveDataRedactor.Redact(dumpResult.StandardError)}");
                }
            }

            await using (var compressedInput = new FileStream(tempGzipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            await using (var encryptedOutput = new FileStream(tempEncryptedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ExternalProcessSpec encryptSpec;
                if (tool == "age")
                {
                    encryptSpec = new ExternalProcessSpec(
                        FileName: options.AgePath,
                        Arguments: ["-r", ageRecipient!.Trim()],
                        EnvironmentVariables: new Dictionary<string, string?>());
                }
                else
                {
                    tempPassphrasePath = Path.Combine(parentDir, $".tmp-pass-{Guid.NewGuid():N}");
                    await File.WriteAllTextAsync(tempPassphrasePath, options.Passphrase, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    TrySetOwnerOnlyUnixPermissions(tempPassphrasePath);

                    encryptSpec = new ExternalProcessSpec(
                        FileName: options.GpgPath,
                        Arguments:
                        [
                            "--symmetric",
                            "--cipher-algo", "AES256",
                            "--batch",
                            "--yes",
                            "--pinentry-mode", "loopback",
                            "--passphrase-file", tempPassphrasePath,
                            "-o", "-"
                        ],
                        EnvironmentVariables: new Dictionary<string, string?>());
                }

                var encryptResult = await processRunner.RunAsync(encryptSpec, compressedInput, encryptedOutput, cancellationToken).ConfigureAwait(false);
                if (encryptResult.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"{tool} encryption failed with exit code {encryptResult.ExitCode}: {SensitiveDataRedactor.Redact(encryptResult.StandardError)}");
                }
            }

            TrySetOwnerOnlyUnixPermissions(tempEncryptedPath);

            var sha256Hex = await ComputeSha256HexAsync(tempEncryptedPath, cancellationToken).ConfigureAwait(false);
            var sizeBytes = new FileInfo(tempEncryptedPath).Length;

            File.Move(tempEncryptedPath, finalPath, overwrite: true);
            TrySetOwnerOnlyUnixPermissions(finalPath);

            logger.LogInformation(
                "Created encrypted PostgreSQL backup ({Tool}, {SizeBytes} bytes, sha256={Sha256Prefix}).",
                tool,
                sizeBytes,
                sha256Hex[..12]);

            return new BackupExecutionResult(
                FilePath: finalPath,
                SizeBytes: sizeBytes,
                Sha256Hex: sha256Hex,
                EncryptionTool: tool,
                CreatedAtUtc: createdAtUtc);
        }
        finally
        {
            TryDeleteFile(tempGzipPath);
            TryDeleteFile(tempEncryptedPath);
            if (tempPassphrasePath is not null)
            {
                TryDeleteFile(tempPassphrasePath);
            }
        }
    }

    internal static IReadOnlyDictionary<string, string?> BuildPgEnvironment(string connectionString)
    {
        var csb = new NpgsqlConnectionStringBuilder(connectionString);
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["PGHOST"] = string.IsNullOrWhiteSpace(csb.Host) ? "localhost" : csb.Host,
            ["PGPORT"] = csb.Port.ToString(CultureInfo.InvariantCulture),
            ["PGDATABASE"] = string.IsNullOrWhiteSpace(csb.Database) ? "postgres" : csb.Database,
            ["PGUSER"] = string.IsNullOrWhiteSpace(csb.Username) ? "postgres" : csb.Username,
            ["PGPASSWORD"] = csb.Password,
            ["PGSSLMODE"] = csb.SslMode switch
            {
                SslMode.Disable => "disable",
                SslMode.Allow => "allow",
                SslMode.Prefer => "prefer",
                SslMode.Require => "require",
                SslMode.VerifyCA => "verify-ca",
                SslMode.VerifyFull => "verify-full",
                _ => "prefer"
            }
        };

        return env;
    }

    private static string ResolveFinalOutputPath(
        string? outputPath,
        string defaultDirectory,
        string tool,
        DateTimeOffset createdAtUtc)
    {
        var defaultFileName = $"parabellum-backup-{createdAtUtc.UtcDateTime:yyyyMMdd-HHmmss}Z.sql.gz.{tool}";
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return Path.Combine(defaultDirectory, defaultFileName);
        }

        var trimmed = outputPath.Trim();
        if (Directory.Exists(trimmed) ||
            trimmed.EndsWith(Path.DirectorySeparatorChar) ||
            trimmed.EndsWith(Path.AltDirectorySeparatorChar))
        {
            return Path.Combine(trimmed, defaultFileName);
        }

        return Path.GetFullPath(trimmed);
    }

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        await using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void TrySetOwnerOnlyUnixPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temporary artifact cleanup
        }
    }
}
