using Parabellum.Application.Pluggy;
using Parabellum.Domain.Services;

namespace Parabellum.Application.Sync;

public static class PluggyRecordMapper
{
    public static string MapAccountType(string? rawType, string? rawSubtype)
    {
        if (string.Equals(rawType, "CREDIT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawSubtype, "CREDIT_CARD", StringComparison.OrdinalIgnoreCase))
        {
            return "credit_card";
        }

        if (string.Equals(rawSubtype, "SAVINGS_ACCOUNT", StringComparison.OrdinalIgnoreCase))
        {
            return "savings";
        }

        if (string.Equals(rawType, "BANK", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawSubtype, "CHECKING_ACCOUNT", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawSubtype, "PAYMENT_ACCOUNT", StringComparison.OrdinalIgnoreCase))
        {
            return "checking";
        }

        return "other";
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
        decimal currentAccountBalance,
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

        if (bill.TotalAmount <= 0m || hasPaymentMatched)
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
            if (bill.DueDate == activeAccountDueDate.Value && currentAccountBalance > 0m)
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
