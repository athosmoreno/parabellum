namespace Parabellum.Domain.Entities;

public sealed class Category
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string FlowKind { get; set; } = "expense";
    public decimal? MonthlyBudget { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class CategorizationRule
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string RuleKey { get; set; }
    public int Priority { get; set; }
    public required string Pattern { get; set; }
    public bool IsRegex { get; set; }
    public Guid? TargetCategoryId { get; set; }
    public required string TargetCategoryName { get; set; }
    public bool ForceRecurring { get; set; }
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class InstallmentGroup
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public required string NormalizedMerchant { get; set; }
    public decimal InstallmentAmount { get; set; }
    public short TotalInstallments { get; set; }
    public DateOnly FirstInstallmentDate { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class RecurringSeries
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public required string NormalizedMerchant { get; set; }
    public decimal AverageAmount { get; set; }
    public short ExpectedDayOfMonth { get; set; }
    public bool IsActive { get; set; } = true;
    public DateOnly LastDetectedDate { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class Transaction
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public Guid? BillId { get; set; }
    public required string PluggyTransactionId { get; set; }
    public required string DedupHash { get; set; }
    public DateOnly BusinessDate { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
    public required string OriginalDescription { get; set; }
    public required string NormalizedMerchant { get; set; }
    public decimal SignedAmount { get; set; }
    public string CurrencyCode { get; set; } = "BRL";
    public string? PluggyCategory { get; set; }
    public Guid? FinalCategoryId { get; set; }
    public required string FinalCategoryName { get; set; }
    public required string CategorySource { get; set; }
    public required string FlowType { get; set; }
    public required string Status { get; set; }
    public short? InstallmentCurrent { get; set; }
    public short? InstallmentTotal { get; set; }
    public Guid? InstallmentGroupId { get; set; }
    public Guid? RecurringSeriesId { get; set; }
    public Guid? PairedTransactionId { get; set; }
    public bool IsRecurring { get; set; }
    public string? NotionPageId { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Account? Account { get; set; }
    public Bill? Bill { get; set; }
    public Category? FinalCategory { get; set; }
}
