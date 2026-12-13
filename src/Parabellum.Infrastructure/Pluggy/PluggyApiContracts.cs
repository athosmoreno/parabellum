using System.Text.Json.Serialization;

namespace Parabellum.Infrastructure.Pluggy;

internal sealed record PluggyPagedResponse<T>(
    [property: JsonPropertyName("page")] int? Page,
    [property: JsonPropertyName("total")] int? Total,
    [property: JsonPropertyName("totalPages")] int? TotalPages,
    [property: JsonPropertyName("results")] List<T>? Results);

internal sealed record PluggyCursorResponse<T>(
    [property: JsonPropertyName("results")] List<T>? Results,
    [property: JsonPropertyName("next")] string? Next);

internal sealed record PluggyItemWire(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("connector")] PluggyConnectorWire? Connector,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("executionStatus")] string? ExecutionStatus,
    [property: JsonPropertyName("lastUpdatedAt")] string? LastUpdatedAt,
    [property: JsonPropertyName("consentExpiresAt")] string? ConsentExpiresAt,
    [property: JsonPropertyName("error")] PluggyErrorWire? Error);

internal sealed record PluggyConnectorWire(
    [property: JsonPropertyName("id")] int? Id,
    [property: JsonPropertyName("name")] string? Name);

internal sealed record PluggyErrorWire(
    [property: JsonPropertyName("code")] string? Code,
    [property: JsonPropertyName("message")] string? Message);

// Intentionally omits taxNumber and owner so personal tax/holder PII is never bound in memory.
internal sealed record PluggyAccountWire(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("itemId")] string? ItemId,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("subtype")] string? Subtype,
    [property: JsonPropertyName("number")] string? Number,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("marketingName")] string? MarketingName,
    [property: JsonPropertyName("balance")] decimal? Balance,
    [property: JsonPropertyName("currencyCode")] string? CurrencyCode,
    [property: JsonPropertyName("creditData")] PluggyCreditDataWire? CreditData);

internal sealed record PluggyCreditDataWire(
    [property: JsonPropertyName("level")] string? Level,
    [property: JsonPropertyName("brand")] string? Brand,
    [property: JsonPropertyName("balanceCloseDate")] string? BalanceCloseDate,
    [property: JsonPropertyName("balanceDueDate")] string? BalanceDueDate,
    [property: JsonPropertyName("availableCreditLimit")] decimal? AvailableCreditLimit,
    [property: JsonPropertyName("creditLimit")] decimal? CreditLimit,
    [property: JsonPropertyName("minimumPayment")] decimal? MinimumPayment,
    [property: JsonPropertyName("status")] string? Status);

internal sealed record PluggyBillWire(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("dueDate")] string? DueDate,
    [property: JsonPropertyName("billClosingDate")] string? BillClosingDate,
    [property: JsonPropertyName("totalAmount")] decimal? TotalAmount,
    [property: JsonPropertyName("totalAmountCurrencyCode")] string? TotalAmountCurrencyCode,
    [property: JsonPropertyName("minimumPaymentAmount")] decimal? MinimumPaymentAmount);

internal sealed record PluggyTransactionWire(
    [property: JsonPropertyName("id")] string? Id,
    [property: JsonPropertyName("accountId")] string? AccountId,
    [property: JsonPropertyName("date")] string? Date,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("descriptionRaw")] string? DescriptionRaw,
    [property: JsonPropertyName("amount")] decimal? Amount,
    [property: JsonPropertyName("amountInAccountCurrency")] decimal? AmountInAccountCurrency,
    [property: JsonPropertyName("currencyCode")] string? CurrencyCode,
    [property: JsonPropertyName("category")] string? Category,
    [property: JsonPropertyName("type")] string? Type,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("operationType")] string? OperationType,
    [property: JsonPropertyName("merchant")] PluggyMerchantWire? Merchant,
    [property: JsonPropertyName("creditCardMetadata")] PluggyCreditCardMetadataWire? CreditCardMetadata);

internal sealed record PluggyMerchantWire(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("businessName")] string? BusinessName);

internal sealed record PluggyCreditCardMetadataWire(
    [property: JsonPropertyName("installmentNumber")] int? InstallmentNumber,
    [property: JsonPropertyName("totalInstallments")] int? TotalInstallments,
    [property: JsonPropertyName("billId")] string? BillId,
    [property: JsonPropertyName("purchaseDate")] string? PurchaseDate);
