using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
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

        var errorCode = string.IsNullOrWhiteSpace(wire.Error?.Code)
            ? null
            : PluggyRecordMapper.Truncate(wire.Error.Code.Trim(), 128);

        return new PluggyItemDto(
            Id: PluggyRecordMapper.Truncate(wire.Id.Trim(), 64),
            ConnectorName: PluggyRecordMapper.Truncate(
                string.IsNullOrWhiteSpace(wire.Connector?.Name) ? "Meu Pluggy" : wire.Connector.Name.Trim(),
                160),
            Status: PluggyRecordMapper.Truncate(
                string.IsNullOrWhiteSpace(wire.Status) ? "UNKNOWN" : wire.Status.Trim(),
                64),
            ExecutionStatus: wire.ExecutionStatus is null ? null : PluggyRecordMapper.Truncate(wire.ExecutionStatus.Trim(), 64),
            LastUpdatedAt: ParseFlexibleTimestamp(wire.LastUpdatedAt),
            ConsentExpiresAt: ParseFlexibleTimestamp(wire.ConsentExpiresAt),
            ErrorCode: errorCode,
            ErrorMessage: errorCode is null && string.IsNullOrWhiteSpace(wire.Error?.Message)
                ? null
                : PluggyRecordMapper.SanitizeUpstreamErrorMessage(errorCode));
    }

    public async Task<IReadOnlyList<PluggyAccountDto>> GetAccountsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
        => (await GetAccountsWithWarningsAsync(itemId, cancellationToken).ConfigureAwait(false)).Items;

    public async Task<PluggyFetchResult<PluggyAccountDto>> GetAccountsWithWarningsAsync(
        string itemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);

        var accounts = new List<PluggyAccountDto>();
        var warnings = new List<string>();
        var currentPage = 1;
        var truncated = false;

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
                        var warning = $"Skipped account entry without id on item {SensitiveDataRedactor.MaskIdentifier(itemId)}.";
                        warnings.Add(warning);
                        logger.LogWarning("{Warning}", warning);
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
                        Id: PluggyRecordMapper.Truncate(raw.Id.Trim(), 64),
                        ItemId: PluggyRecordMapper.Truncate(string.IsNullOrWhiteSpace(raw.ItemId) ? itemId.Trim() : raw.ItemId.Trim(), 64),
                        Type: string.IsNullOrWhiteSpace(raw.Type) ? "BANK" : raw.Type.Trim(),
                        Subtype: raw.Subtype is null ? null : PluggyRecordMapper.Truncate(raw.Subtype.Trim(), 64),
                        Name: PluggyRecordMapper.Truncate(
                            !string.IsNullOrWhiteSpace(raw.Name)
                                ? raw.Name.Trim()
                                : raw.MarketingName?.Trim() ?? "Conta",
                            200),
                        MarketingName: raw.MarketingName?.Trim(),
                        LastFourDigits: SensitiveDataRedactor.ExtractLastFourDigits(raw.Number),
                        Balance: raw.Balance,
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
            if (currentPage > MaxPaginationPagesGuard)
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            warnings.Add($"Accounts pagination truncated at {MaxPaginationPagesGuard} pages for item {SensitiveDataRedactor.MaskIdentifier(itemId)}.");
        }

        return new PluggyFetchResult<PluggyAccountDto>(accounts, warnings, IsTruncated: truncated);
    }

    public async Task<IReadOnlyList<PluggyBillDto>> GetBillsAsync(
        string accountId,
        CancellationToken cancellationToken = default)
        => (await GetBillsWithWarningsAsync(accountId, cancellationToken).ConfigureAwait(false)).Items;

    public async Task<PluggyFetchResult<PluggyBillDto>> GetBillsWithWarningsAsync(
        string accountId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var bills = new List<PluggyBillDto>();
        var warnings = new List<string>();
        var currentPage = 1;
        var truncated = false;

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
                        var warning = $"Skipped bill entry with missing id or dueDate on account {SensitiveDataRedactor.MaskIdentifier(accountId)}.";
                        warnings.Add(warning);
                        logger.LogWarning("{Warning}", warning);
                        continue;
                    }

                    bills.Add(new PluggyBillDto(
                        Id: PluggyRecordMapper.Truncate(raw.Id.Trim(), 64),
                        DueDate: dueDate.Value,
                        ClosingDate: ParseFlexibleDateOnly(raw.BillClosingDate),
                        TotalAmount: raw.TotalAmount,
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
            if (currentPage > MaxPaginationPagesGuard)
            {
                truncated = true;
            }
        }

        if (truncated)
        {
            warnings.Add($"Bills pagination truncated at {MaxPaginationPagesGuard} pages for account {SensitiveDataRedactor.MaskIdentifier(accountId)}.");
        }

        return new PluggyFetchResult<PluggyBillDto>(bills, warnings, IsTruncated: truncated);
    }

    public async Task<IReadOnlyList<PluggyTransactionDto>> GetTransactionsAsync(
        string accountId,
        DateOnly? fromDate,
        CancellationToken cancellationToken = default)
        => (await GetTransactionsWithWarningsAsync(accountId, fromDate, cancellationToken).ConfigureAwait(false)).Items;

    public async Task<PluggyFetchResult<PluggyTransactionDto>> GetTransactionsWithWarningsAsync(
        string accountId,
        DateOnly? fromDate,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);

        var transactions = new List<PluggyTransactionDto>();
        var warnings = new List<string>();
        var visitedPaths = new HashSet<string>(StringComparer.Ordinal);

        var currentPath = BuildInitialTransactionsPath(accountId.Trim(), fromDate);
        var pageCount = 0;
        var truncated = false;

        while (!string.IsNullOrWhiteSpace(currentPath))
        {
            if (pageCount >= MaxPaginationPagesGuard)
            {
                var warning = $"Transactions pagination truncated at {MaxPaginationPagesGuard} pages for account {SensitiveDataRedactor.MaskIdentifier(accountId)}.";
                warnings.Add(warning);
                logger.LogWarning("{Warning}", warning);
                truncated = true;
                break;
            }

            if (!visitedPaths.Add(currentPath))
            {
                var warning = $"Repeated cursor detected while paging Pluggy v2/transactions for account {SensitiveDataRedactor.MaskIdentifier(accountId)}; pagination stopped.";
                warnings.Add(warning);
                logger.LogWarning("{Warning}", warning);
                truncated = true;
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
                        var warning = $"Skipped transaction with missing id or date on account {SensitiveDataRedactor.MaskIdentifier(accountId)}.";
                        warnings.Add(warning);
                        logger.LogWarning("{Warning}", warning);
                        continue;
                    }

                    var rawAmount = raw.AmountInAccountCurrency ?? raw.Amount;
                    if (!rawAmount.HasValue)
                    {
                        var warning = $"Skipped transaction {SensitiveDataRedactor.MaskIdentifier(raw.Id)} with missing amount on account {SensitiveDataRedactor.MaskIdentifier(accountId)}.";
                        warnings.Add(warning);
                        logger.LogWarning("{Warning}", warning);
                        continue;
                    }

                    var metadata = raw.CreditCardMetadata is null
                        ? null
                        : new PluggyCreditCardMetadataDto(
                            InstallmentNumber: raw.CreditCardMetadata.InstallmentNumber,
                            TotalInstallments: raw.CreditCardMetadata.TotalInstallments,
                            BillId: raw.CreditCardMetadata.BillId is null ? null : PluggyRecordMapper.Truncate(raw.CreditCardMetadata.BillId.Trim(), 64),
                            PurchaseDate: ParseFlexibleTimestamp(raw.CreditCardMetadata.PurchaseDate));

                    var currencyCode = raw.AmountInAccountCurrency.HasValue
                        ? "BRL"
                        : NormalizeCurrency(raw.CurrencyCode);

                    transactions.Add(new PluggyTransactionDto(
                        Id: PluggyRecordMapper.Truncate(raw.Id.Trim(), 64),
                        AccountId: PluggyRecordMapper.Truncate(string.IsNullOrWhiteSpace(raw.AccountId) ? accountId.Trim() : raw.AccountId.Trim(), 64),
                        OccurredAt: occurredAt.Value,
                        Description: PluggyRecordMapper.Truncate(
                            !string.IsNullOrWhiteSpace(raw.Description)
                                ? raw.Description.Trim()
                                : raw.DescriptionRaw?.Trim() ?? "Sem descricao",
                            512),
                        DescriptionRaw: raw.DescriptionRaw is null ? null : PluggyRecordMapper.Truncate(raw.DescriptionRaw.Trim(), 512),
                        Amount: rawAmount.Value,
                        CurrencyCode: currencyCode,
                        Category: raw.Category is null ? null : PluggyRecordMapper.Truncate(raw.Category.Trim(), 160),
                        Type: raw.Type?.Trim(),
                        Status: string.IsNullOrWhiteSpace(raw.Status) ? "POSTED" : raw.Status.Trim(),
                        OperationType: raw.OperationType?.Trim(),
                        MerchantName: raw.Merchant?.Name is null ? null : PluggyRecordMapper.Truncate(raw.Merchant.Name.Trim(), 200),
                        MerchantBusinessName: raw.Merchant?.BusinessName is null ? null : PluggyRecordMapper.Truncate(raw.Merchant.BusinessName.Trim(), 200),
                        CreditCardMetadata: metadata,
                        IsAmountInAccountCurrency: raw.AmountInAccountCurrency.HasValue));
                }
            }

            currentPath = ResolveNextTransactionsPath(response?.Next);
        }

        return new PluggyFetchResult<PluggyTransactionDto>(transactions, warnings, IsTruncated: truncated);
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
        => string.IsNullOrWhiteSpace(rawCurrency)
            ? "BRL"
            : PluggyRecordMapper.Truncate(rawCurrency.Trim().ToUpperInvariant(), 8);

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
