namespace Parabellum.Domain.Entities;

public sealed class SyncRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string TriggerSource { get; set; }
    public bool IsFullSync { get; set; }
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? FinishedAtUtc { get; set; }
    public required string Status { get; set; }
    public int ItemsProcessed { get; set; }
    public int AccountsProcessed { get; set; }
    public int BillsCreated { get; set; }
    public int BillsUpdated { get; set; }
    public int TransactionsCreated { get; set; }
    public int TransactionsUpdated { get; set; }
    public int NotionSyncedCount { get; set; }
    public string? ErrorsJson { get; set; }
}

public sealed class NotionMapping
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string EntityType { get; set; }
    public Guid LocalEntityId { get; set; }
    public required string NotionPageId { get; set; }
    public required string ContentHash { get; set; }
    public DateTimeOffset LastPushedAtUtc { get; set; }
    public DateTimeOffset? LastSeenEditedAtUtc { get; set; }
}

public sealed class DailySummary
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateOnly ReferenceDate { get; set; }
    public decimal TotalExpenses { get; set; }
    public decimal TotalIncome { get; set; }
    public required string RenderedMessage { get; set; }
    public DateTimeOffset? TelegramSentAtUtc { get; set; }
    public string? NotionPageId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class AppSetting
{
    public required string Key { get; set; }
    public required string TypedValueJson { get; set; }
    public required string ValueType { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public required string UpdatedBy { get; set; }
}

public sealed class ConfigChange
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset ChangedAtUtc { get; set; }
    public required string Source { get; set; }
    public required string SettingKey { get; set; }
    public string? OldValueJson { get; set; }
    public required string NewValueJson { get; set; }
}
