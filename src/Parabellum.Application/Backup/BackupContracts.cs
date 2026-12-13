namespace Parabellum.Application.Backup;

public sealed record BackupRequest(
    string? OutputPath = null,
    string? AgeRecipientOverride = null,
    string? EncryptionToolOverride = null);

public sealed record BackupExecutionResult(
    string FilePath,
    long SizeBytes,
    string Sha256Hex,
    string EncryptionTool,
    DateTimeOffset CreatedAtUtc);

public interface IDatabaseBackupService
{
    Task<BackupExecutionResult> CreateBackupAsync(
        BackupRequest request,
        CancellationToken cancellationToken = default);
}
