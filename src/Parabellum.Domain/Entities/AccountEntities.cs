namespace Parabellum.Domain.Entities;

public sealed class Connection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string PluggyItemId { get; set; }
    public required string ConnectorName { get; set; }
    public required string Status { get; set; }
    public string? ExecutionStatus { get; set; }
    public DateTimeOffset? LastPluggyUpdatedAtUtc { get; set; }
    public DateTimeOffset? LastSyncedAtUtc { get; set; }
    public DateTimeOffset? ConsentExpiresAtUtc { get; set; }
    public string? LastErrorCode { get; set; }
    public string? LastErrorMessage { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public List<Account> Accounts { get; set; } = [];
}

public sealed class Account
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConnectionId { get; set; }
    public required string PluggyAccountId { get; set; }
    public required string AccountType { get; set; }
    public string? Subtype { get; set; }
    public required string Name { get; set; }
    public string? CustomAlias { get; set; }
    public required string InstitutionName { get; set; }
    public decimal? Balance { get; set; }
    public decimal? CreditLimit { get; set; }
    public decimal? AvailableCreditLimit { get; set; }
    public string CurrencyCode { get; set; } = "BRL";
    public string? LastFourDigits { get; set; }
    public short? ClosingDay { get; set; }
    public short? DueDay { get; set; }
    public DateOnly? CurrentBalanceCloseDate { get; set; }
    public DateOnly? CurrentBalanceDueDate { get; set; }
    public bool IsActive { get; set; } = true;
    public bool InitialHistoryCompleted { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Connection? Connection { get; set; }
    public List<Bill> Bills { get; set; } = [];
    public List<Transaction> Transactions { get; set; } = [];
}

public sealed class Bill
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AccountId { get; set; }
    public required string PluggyBillId { get; set; }
    public decimal? TotalAmount { get; set; }
    public decimal? MinimumPaymentAmount { get; set; }
    public string CurrencyCode { get; set; } = "BRL";
    public DateOnly? ClosingDate { get; set; }
    public DateOnly DueDate { get; set; }
    public required string Status { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public Account? Account { get; set; }
    public List<Transaction> Transactions { get; set; } = [];
}
