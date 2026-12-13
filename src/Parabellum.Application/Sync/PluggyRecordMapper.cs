using Parabellum.Application.Pluggy;
using Parabellum.Domain.Services;

namespace Parabellum.Application.Sync;

public static class PluggyRecordMapper
{
    public static string MapAccountType(string? rawType, string? rawSubtype)
    {
        var typeUpper = rawType?.Trim().ToUpperInvariant() ?? string.Empty;
        var subtypeUpper = rawSubtype?.Trim().ToUpperInvariant() ?? string.Empty;

        if (ContainsAny(typeUpper, "INVEST", "FIXED_INCOME", "MUTUAL_FUND", "SECURITY", "EQUITY", "TREASURY", "ETF", "COE") ||
            ContainsAny(subtypeUpper, "INVEST", "FIXED_INCOME", "MUTUAL_FUND", "SECURITY", "EQUITY", "TREASURY", "ETF", "COE"))
        {
            return "investment";
        }

        if (ContainsAny(typeUpper, "LOAN", "FINANC", "MORTGAGE", "OVERDRAFT") ||
            ContainsAny(subtypeUpper, "LOAN", "FINANC", "MORTGAGE", "OVERDRAFT"))
        {
            return "loan";
        }

        if (string.Equals(typeUpper, "CREDIT", StringComparison.Ordinal) ||
            string.Equals(subtypeUpper, "CREDIT_CARD", StringComparison.Ordinal))
        {
            return "credit_card";
        }

        if (string.Equals(subtypeUpper, "SAVINGS_ACCOUNT", StringComparison.Ordinal))
        {
            return "savings";
        }

        if (string.Equals(typeUpper, "BANK", StringComparison.Ordinal) ||
            string.Equals(subtypeUpper, "CHECKING_ACCOUNT", StringComparison.Ordinal) ||
            string.Equals(subtypeUpper, "PAYMENT_ACCOUNT", StringComparison.Ordinal))
        {
            return "checking";
        }

        return "other";
    }

    private static bool ContainsAny(string source, params string[] tokens)
    {
        foreach (var token in tokens)
        {
            if (source.Contains(token, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public static decimal NormalizeSignedAmount(string accountType, decimal rawAmount, string? pluggyTransactionType)
    {
        // Pluggy normalizes `type` so DEBIT always means money leaving / purchase
        // and CREDIT always means money entering / statement payment / refund,
        // even though credit-card `amount` is positive for purchases (+X) and negative for payments (-X).
        if (string.Equals(pluggyTransactionType, "DEBIT", StringComparison.OrdinalIgnoreCase))
        {
            return -Math.Abs(rawAmount);
        }

        if (string.Equals(pluggyTransactionType, "CREDIT", StringComparison.OrdinalIgnoreCase))
        {
            return Math.Abs(rawAmount);
        }

        if (string.Equals(accountType, "credit_card", StringComparison.OrdinalIgnoreCase))
        {
            return -rawAmount;
        }

        return rawAmount;
    }

    public static string MapTransactionStatus(string? rawStatus)
        => string.Equals(rawStatus, "PENDING", StringComparison.OrdinalIgnoreCase)
            ? "pending"
            : "posted";

    public static string DetermineBillStatus(
        PluggyBillDto bill,
        DateOnly? activeAccountDueDate,
        decimal? currentAccountBalance,
        bool hasPaymentMatched,
        DateOnly todayInSaoPaulo)
    {
        if (bill.ClosingDate.HasValue && bill.ClosingDate.Value > todayInSaoPaulo)
        {
            return "open";
        }

        if (!bill.ClosingDate.HasValue && bill.DueDate > todayInSaoPaulo.AddDays(10))
        {
            return "open";
        }

        if (bill.TotalAmount is <= 0m || hasPaymentMatched)
        {
            return "paid";
        }

        if (bill.DueDate >= todayInSaoPaulo)
        {
            return "closed";
        }

        // Only mark past-due bills as overdue if they correspond to the active unpaid card cycle;
        // historical statements older than the active due date retain their original statement total in Pluggy after payment.
        if (activeAccountDueDate.HasValue)
        {
            if (bill.DueDate == activeAccountDueDate.Value && currentAccountBalance is > 0m)
            {
                return "overdue";
            }

            if (bill.DueDate < activeAccountDueDate.Value)
            {
                return "paid";
            }
        }

        if (bill.DueDate < todayInSaoPaulo.AddDays(-15))
        {
            return "paid";
        }

        return "closed";
    }

    public static bool IsItemHealthyForSync(PluggyItemDto item, DateTimeOffset? nowUtc = null)
    {
        if (!string.IsNullOrWhiteSpace(item.ErrorCode))
        {
            return false;
        }

        var referenceNow = nowUtc ?? DateTimeOffset.UtcNow;
        if (item.ConsentExpiresAt.HasValue && item.ConsentExpiresAt.Value <= referenceNow)
        {
            return false;
        }

        var status = item.Status.ToUpperInvariant();
        if (status is "LOGIN_ERROR" or "OUTDATED" or "WAITING_USER_INPUT" or "WAITING_USER_ACTION" or "ERROR")
        {
            return false;
        }

        var execStatus = item.ExecutionStatus?.ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(execStatus) &&
            ContainsAny(
                execStatus,
                "ERROR",
                "EXPIRED",
                "REVOKED",
                "INVALID_CREDENTIALS",
                "TIMEOUT",
                "LOCKED",
                "NOT_GRANTED",
                "SITE_NOT_AVAILABLE",
                "USER_INPUT"))
        {
            return false;
        }

        return true;
    }

    public static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    public static string SanitizeUpstreamErrorMessage(string? errorCode)
        => string.IsNullOrWhiteSpace(errorCode)
            ? "Upstream synchronization error"
            : $"Upstream item error ({Truncate(errorCode.Trim(), 64)})";

    public static bool IsManualCategoryProtected(string? categorySource)
        => string.Equals(categorySource, "manual_notion", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(categorySource, "manual_cli", StringComparison.OrdinalIgnoreCase);

    public static (string CategoryName, string CategorySource) ResolvePluggyCategory(string? rawPluggyCategory)
    {
        if (string.IsNullOrWhiteSpace(rawPluggyCategory))
        {
            return ("Outros", "fallback");
        }

        return (rawPluggyCategory.Trim(), "pluggy");
    }

    public static int? CalculateDaysUntilConsentExpiry(DateTimeOffset? consentExpiresAtUtc, DateOnly todayInSaoPaulo)
    {
        if (!consentExpiresAtUtc.HasValue)
        {
            return null;
        }

        var expiryDate = BrazilTime.ToBusinessDate(consentExpiresAtUtc.Value);
        return expiryDate.DayNumber - todayInSaoPaulo.DayNumber;
    }
}
