namespace Parabellum.Application.Pluggy;

public sealed record PluggyItemDto(
    string Id,
    string ConnectorName,
    string Status,
    string? ExecutionStatus,
    DateTimeOffset? LastUpdatedAt,
    DateTimeOffset? ConsentExpiresAt,
    string? ErrorCode,
    string? ErrorMessage);

public sealed record PluggyCreditDataDto(
    decimal? CreditLimit,
    decimal? AvailableCreditLimit,
    DateOnly? BalanceCloseDate,
    DateOnly? BalanceDueDate,
    decimal? MinimumPayment,
    string? Brand,
    string? Level,
    string? Status);

public sealed record PluggyAccountDto(
    string Id,
    string ItemId,
    string Type,
    string? Subtype,
    string Name,
    string? MarketingName,
    string? LastFourDigits,
    decimal Balance,
    string CurrencyCode,
    PluggyCreditDataDto? CreditData);

public sealed record PluggyBillDto(
    string Id,
    DateOnly DueDate,
    DateOnly? ClosingDate,
    decimal TotalAmount,
    string CurrencyCode,
    decimal? MinimumPaymentAmount);

public sealed record PluggyCreditCardMetadataDto(
    int? InstallmentNumber,
    int? TotalInstallments,
    string? BillId,
    DateTimeOffset? PurchaseDate);

public sealed record PluggyTransactionDto(
    string Id,
    string AccountId,
    DateTimeOffset OccurredAt,
    string Description,
    string? DescriptionRaw,
    decimal Amount,
    string CurrencyCode,
    string? Category,
    string? Type,
    string Status,
    string? OperationType,
    string? MerchantName,
    string? MerchantBusinessName,
    PluggyCreditCardMetadataDto? CreditCardMetadata);

public interface IPluggyClient
{
    Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(string itemId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(string accountId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(
        string accountId,
        DateOnly? fromDate,
        CancellationToken cancellationToken = default);
}
