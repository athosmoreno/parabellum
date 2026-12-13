using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Parabellum.Application.Pluggy;
using Parabellum.Domain.Services;

namespace Parabellum.Infrastructure.Pluggy;

public sealed class PluggyHttpClient(
    HttpClient httpClient,
    ILogger<PluggyHttpClient> logger) : IPluggyClient
{
    private const int DefaultPageSize = 100;
    private const int TransactionsPageSize = 500;
    private const int MaxPaginationPagesGuard = 500;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<PluggyItemDto> GetItemAsync(string itemId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var path = $"items/{Uri.EscapeDataString(itemId.Trim())}";
        var wire = await httpClient
            .GetFromJsonAsync<PluggyItemWire>(path, JsonOptions, cancellationToken)
            .ConfigureAwait(false);

        if (wire is null || string.IsNullOrWhiteSpace(wire.Id))
        {
            throw new InvalidOperationException($"Pluggy returned an invalid item payload for {SensitiveDataRedactor.MaskIdentifier(itemId)}.");
        }

        return new PluggyItemDto(
            Id: wire.Id,
            ConnectorName: string.IsNullOrWhiteSpace(wire.Connector?.Name) ? "Meu Pluggy" : wire.Connector.Name.Trim(),
            Status: string.IsNullOrWhiteSpace(wire.Status) ? "UNKNOWN" : wire.Status.Trim(),
            ExecutionStatus: wire.ExecutionStatus?.Trim(),
            LastUpdatedAt: ParseFlexibleTimestamp(wire.LastUpdatedAt),
            ConsentExpiresAt: ParseFlexibleTimestamp(wire.ConsentExpiresAt),
            ErrorCode: wire.Error?.Code?.Trim(),
            ErrorMessage: SensitiveDataRedactor.Redact(wire.Error?.Message));
    }

    public async Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var accounts = new List<PluggyAccountDto>();
        var currentPage = 1;

        while (currentPage <= MaxPaginationPagesGuard)
        {
            var path = $"accounts?itemId={Uri.EscapeDataString(itemId.Trim())}&page={currentPage}&pageSize={DefaultPageSize}";
            var response = await httpClient
                .GetFromJsonAsync<PluggyPagedResponse<PluggyAccountWire>>(path, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (response?.Results is { Count: > 0 } results)
            {
                foreach (var raw in results)
                {
                    if (string.IsNullOrWhiteSpace(raw.Id))
                    {
                        logger.LogWarning("Skipping Pluggy account entry without an id on item {MaskedItemId}.", SensitiveDataRedactor.MaskIdentifier(itemId));
                        continue;
                    }

                    var creditData = raw.CreditData is null
                        ? null
                        : new PluggyCreditDataDto(
                            CreditLimit: raw.CreditData.CreditLimit,
                            AvailableCreditLimit: raw.CreditData.AvailableCreditLimit,
                            BalanceCloseDate: ParseFlexibleDateOnly(raw.CreditData.BalanceCloseDate),
                            BalanceDueDate: ParseFlexibleDateOnly(raw.CreditData.BalanceDueDate),
                            MinimumPayment: raw.CreditData.MinimumPayment,
                            Brand: raw.CreditData.Brand?.Trim(),
                            Level: raw.CreditData.Level?.Trim(),
                            Status: raw.CreditData.Status?.Trim());

                    accounts.Add(new PluggyAccountDto(
                        Id: raw.Id.Trim(),
                        ItemId: string.IsNullOrWhiteSpace(raw.ItemId) ? itemId.Trim() : raw.ItemId.Trim(),
                        Type: string.IsNullOrWhiteSpace(raw.Type) ? "BANK" : raw.Type.Trim(),
                        Subtype: raw.Subtype?.Trim(),
                        Name: !string.IsNullOrWhiteSpace(raw.Name)
                            ? raw.Name.Trim()
                            : raw.MarketingName?.Trim() ?? "Conta",
                        MarketingName: raw.MarketingName?.Trim(),
                        LastFourDigits: SensitiveDataRedactor.ExtractLastFourDigits(raw.Number),
                        Balance: raw.Balance ?? 0m,
                        CurrencyCode: NormalizeCurrency(raw.CurrencyCode),
                        CreditData: creditData));
                }
            }

            var totalPages = response?.TotalPages ?? 1;
            if (currentPage >= totalPages || response?.Results is null or { Count: 0 })
            {
                break;
            }

            currentPage++;
        }

        return accounts;
    }

    public async Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var bills = new List<PluggyBillDto>();
        var currentPage = 1;

        while (currentPage <= MaxPaginationPagesGuard)
        {
            var path = $"bills?accountId={Uri.EscapeDataString(accountId.Trim())}&page={currentPage}&pageSize={DefaultPageSize}";
            var response = await httpClient
                .GetFromJsonAsync<PluggyPagedResponse<PluggyBillWire>>(path, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (response?.Results is { Count: > 0 } results)
            {
                foreach (var raw in results)
                {
                    var dueDate = ParseFlexibleDateOnly(raw.DueDate);
                    if (string.IsNullOrWhiteSpace(raw.Id) || dueDate is null)
                    {
                        logger.LogWarning(
                            "Skipping Pluggy bill entry with missing id or dueDate on account {MaskedAccountId}.",
                            SensitiveDataRedactor.MaskIdentifier(accountId));
                        continue;
                    }

                    bills.Add(new PluggyBillDto(
                        Id: raw.Id.Trim(),
                        DueDate: dueDate.Value,
                        ClosingDate: ParseFlexibleDateOnly(raw.BillClosingDate),
                        TotalAmount: raw.TotalAmount ?? 0m,
                        CurrencyCode: NormalizeCurrency(raw.TotalAmountCurrencyCode),
                        MinimumPaymentAmount: raw.MinimumPaymentAmount));
                }
            }

            var totalPages = response?.TotalPages ?? 1;
            if (currentPage >= totalPages || response?.Results is null or { Count: 0 })
            {
                break;
            }

            currentPage++;
        }

        return bills;
    }

    public async Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(
        string accountId,
        DateOnly? fromDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var transactions = new List<PluggyTransactionDto>();
        var visitedPaths = new HashSet<string>(StringComparer.Ordinal);

        var currentPath = BuildInitialTransactionsPath(accountId.Trim(), fromDate);
        var pageCount = 0;

        while (!string.IsNullOrWhiteSpace(currentPath) && pageCount < MaxPaginationPagesGuard)
        {
            if (!visitedPaths.Add(currentPath))
            {
                logger.LogWarning(
                    "Detected repeated cursor token while paging Pluggy v2/transactions for account {MaskedAccountId}; stopping pagination safely.",
                    SensitiveDataRedactor.MaskIdentifier(accountId));
                break;
            }

            pageCount++;

            var response = await httpClient
                .GetFromJsonAsync<PluggyCursorResponse<PluggyTransactionWire>>(currentPath, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (response?.Results is { Count: > 0 } results)
            {
                foreach (var raw in results)
                {
                    var occurredAt = ParseFlexibleTimestamp(raw.Date);
                    if (string.IsNullOrWhiteSpace(raw.Id) || occurredAt is null)
                    {
                        logger.LogWarning(
                            "Skipping Pluggy transaction with missing id or date on account {MaskedAccountId}.",
                            SensitiveDataRedactor.MaskIdentifier(accountId));
                        continue;
                    }

                    var metadata = raw.CreditCardMetadata is null
                        ? null
                        : new PluggyCreditCardMetadataDto(
                            InstallmentNumber: raw.CreditCardMetadata.InstallmentNumber,
                            TotalInstallments: raw.CreditCardMetadata.TotalInstallments,
                            BillId: raw.CreditCardMetadata.BillId?.Trim(),
                            PurchaseDate: ParseFlexibleTimestamp(raw.CreditCardMetadata.PurchaseDate));

                    var effectiveAmount = raw.AmountInAccountCurrency ?? raw.Amount ?? 0m;

                    transactions.Add(new PluggyTransactionDto(
                        Id: raw.Id.Trim(),
                        AccountId: string.IsNullOrWhiteSpace(raw.AccountId) ? accountId.Trim() : raw.AccountId.Trim(),
                        OccurredAt: occurredAt.Value,
                        Description: !string.IsNullOrWhiteSpace(raw.Description)
                            ? raw.Description.Trim()
                            : raw.DescriptionRaw?.Trim() ?? "Sem descricao",
                        DescriptionRaw: raw.DescriptionRaw?.Trim(),
                        Amount: effectiveAmount,
                        CurrencyCode: NormalizeCurrency(raw.CurrencyCode),
                        Category: raw.Category?.Trim(),
                        Type: raw.Type?.Trim(),
                        Status: string.IsNullOrWhiteSpace(raw.Status) ? "POSTED" : raw.Status.Trim(),
                        OperationType: raw.OperationType?.Trim(),
                        MerchantName: raw.Merchant?.Name?.Trim(),
                        MerchantBusinessName: raw.Merchant?.BusinessName?.Trim(),
                        CreditCardMetadata: metadata));
                }
            }

            currentPath = ResolveNextTransactionsPath(response?.Next);
        }

        return transactions;
    }

    private static string BuildInitialTransactionsPath(string accountId, DateOnly? fromDate)
    {
        var baseQuery = $"v2/transactions?accountId={Uri.EscapeDataString(accountId)}&pageSize={TransactionsPageSize}";
        return fromDate.HasValue
            ? $"{baseQuery}&from={fromDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : baseQuery;
    }

    private static string? ResolveNextTransactionsPath(string? nextCursorValue)
    {
        if (string.IsNullOrWhiteSpace(nextCursorValue))
        {
            return null;
        }

        var trimmed = nextCursorValue.Trim();

        // Standard Pluggy v2 cursor format: "?accountId=...&after=..."
        if (trimmed.StartsWith('?'))
        {
            return $"v2/transactions{trimmed}";
        }

        if (trimmed.StartsWith("/v2/transactions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed.TrimStart('/');
        }

        if (trimmed.StartsWith("v2/transactions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var absoluteUri) &&
            absoluteUri.AbsolutePath.EndsWith("/v2/transactions", StringComparison.OrdinalIgnoreCase))
        {
            return $"v2/transactions{absoluteUri.Query}";
        }

        throw new InvalidOperationException("Pluggy returned an unexpected next cursor path outside /v2/transactions.");
    }

    private static string NormalizeCurrency(string? rawCurrency)
        => string.IsNullOrWhiteSpace(rawCurrency) ? "BRL" : rawCurrency.Trim().ToUpperInvariant();

    internal static DateOnly? ParseFlexibleDateOnly(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            return dateOnly;
        }

        var timestamp = ParseFlexibleTimestamp(trimmed);
        return timestamp.HasValue ? BrazilTime.ToBusinessDate(timestamp.Value) : null;
    }

    internal static DateTimeOffset? ParseFlexibleTimestamp(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();

        // Bare YYYY-MM-DD dates have no time component: anchor at 12:00 local America/Sao_Paulo
        // so UTC conversion never shifts the business date into the previous calendar day.
        if (DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var bareDate))
        {
            var localNoon = bareDate.ToDateTime(new TimeOnly(12, 0));
            var offset = BrazilTime.SaoPauloTimeZone.GetUtcOffset(localNoon);
            return new DateTimeOffset(localNoon, offset).ToUniversalTime();
        }

        // Offset-less ISO local timestamps (e.g. "2026-07-20T00:00:00") are interpreted in America/Sao_Paulo.
        if (!HasExplicitUtcOrOffset(trimmed) &&
            DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDateTime))
        {
            var unspecified = DateTime.SpecifyKind(localDateTime, DateTimeKind.Unspecified);
            var offset = BrazilTime.SaoPauloTimeZone.GetUtcOffset(unspecified);
            return new DateTimeOffset(unspecified, offset).ToUniversalTime();
        }

        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedOffset))
        {
            return parsedOffset.ToUniversalTime();
        }

        return null;
    }

    private static bool HasExplicitUtcOrOffset(string isoValue)
    {
        if (isoValue.EndsWith('Z') || isoValue.EndsWith('z'))
        {
            return true;
        }

        var timeSeparatorIndex = isoValue.IndexOf('T');
        if (timeSeparatorIndex < 0)
        {
            timeSeparatorIndex = isoValue.IndexOf(' ');
        }

        if (timeSeparatorIndex < 0)
        {
            return false;
        }

        var timePortion = isoValue[(timeSeparatorIndex + 1)..];
        return timePortion.Contains('+') || timePortion.Contains('-');
    }
}
