using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Parabellum.Domain.Services;

public static partial class TransactionFingerprint
{
    public static string NormalizeMerchant(string? merchantName, string? rawDescription)
    {
        var candidate = !string.IsNullOrWhiteSpace(merchantName)
            ? merchantName
            : rawDescription ?? "UNKNOWN";

        var withoutDiacritics = RemoveDiacritics(candidate).Trim();
        var withoutInstallmentToken = TrailingInstallmentSuffixRegex().Replace(withoutDiacritics, " ");
        var collapsed = MultipleWhitespaceRegex().Replace(withoutInstallmentToken, " ").Trim();

        return string.IsNullOrWhiteSpace(collapsed) ? "UNKNOWN" : collapsed;
    }

    public static string ComputeDedupHash(
        Guid accountId,
        decimal signedAmount,
        string normalizedMerchant,
        string rawDescription)
    {
        var canonicalMerchant = NormalizeForHash(normalizedMerchant);
        var canonicalDescription = NormalizeForHash(TrailingInstallmentSuffixRegex().Replace(rawDescription, " "));
        var amountFormatted = signedAmount.ToString("0.00", CultureInfo.InvariantCulture);

        var payload = $"{accountId:N}|{amountFormatted}|{canonicalMerchant}|{canonicalDescription}";
        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hashBytes);
    }

    public static (short? Current, short? Total) DetectInstallments(
        int? metadataCurrent,
        int? metadataTotal,
        string? description,
        DateOnly businessDate)
    {
        if (metadataCurrent is > 0 and <= 120 &&
            metadataTotal is > 1 and <= 120 &&
            metadataCurrent <= metadataTotal)
        {
            return ((short)metadataCurrent.Value, (short)metadataTotal.Value);
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return (null, null);
        }

        var explicitMatch = ExplicitParcelaRegex().Match(description);
        if (explicitMatch.Success &&
            TryParseValidInstallmentPair(explicitMatch.Groups[1].Value, explicitMatch.Groups[2].Value, out var current, out var total))
        {
            return (current, total);
        }

        var slashMatch = SlashInstallmentRegex().Match(description);
        if (slashMatch.Success &&
            TryParseValidInstallmentPair(slashMatch.Groups[1].Value, slashMatch.Groups[2].Value, out current, out total))
        {
            // Guard against dd/MM date tokens embedded in descriptions (e.g. "COMPRA 12/12").
            if (current == businessDate.Day && total == businessDate.Month)
            {
                return (null, null);
            }

            return (current, total);
        }

        return (null, null);
    }

    public static string ClassifyInitialFlowType(
        string accountType,
        decimal signedAmount,
        string? rawDescription,
        string? operationType)
    {
        var isCashflowAccount =
            string.Equals(accountType, "checking", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(accountType, "savings", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(accountType, "credit_card", StringComparison.OrdinalIgnoreCase);

        if (!isCashflowAccount)
        {
            return "non_cashflow";
        }

        var normalizedUpper = NormalizeForHash(rawDescription ?? string.Empty);

        if (BillPaymentDescriptionRegex().IsMatch(normalizedUpper))
        {
            return "bill_payment";
        }

        if (string.Equals(accountType, "credit_card", StringComparison.OrdinalIgnoreCase))
        {
            if (signedAmount > 0m)
            {
                if (CardPaymentCreditDescriptionRegex().IsMatch(normalizedUpper))
                {
                    return "bill_payment";
                }

                // Credits on credit cards without explicit bill-payment cues are treated as refunds
                // so they offset card spending rather than silently hiding as bill payments.
                return "refund";
            }

            return "expense";
        }

        if (!string.IsNullOrWhiteSpace(operationType) &&
            operationType.Contains("SAME_OWNERSHIP", StringComparison.OrdinalIgnoreCase))
        {
            return "internal_transfer";
        }

        return signedAmount >= 0m ? "income" : "expense";
    }

    public static bool HasTransferHint(string? rawDescription, string? normalizedMerchant, string? operationType)
    {
        if (!string.IsNullOrWhiteSpace(operationType))
        {
            var op = operationType.ToUpperInvariant();
            if (op.Contains("TRANSFER", StringComparison.Ordinal) ||
                op.Contains("PIX", StringComparison.Ordinal) ||
                op.Contains("TED", StringComparison.Ordinal) ||
                op.Contains("DOC", StringComparison.Ordinal) ||
                op.Contains("SAME_OWNERSHIP", StringComparison.Ordinal))
            {
                return true;
            }
        }

        var descUpper = NormalizeForHash(rawDescription ?? string.Empty);
        if (TransferHintDescriptionRegex().IsMatch(descUpper))
        {
            return true;
        }

        var merchantUpper = NormalizeForHash(normalizedMerchant ?? string.Empty);
        return TransferHintDescriptionRegex().IsMatch(merchantUpper);
    }

    private static bool TryParseValidInstallmentPair(string rawCurrent, string rawTotal, out short current, out short total)
    {
        current = 0;
        total = 0;

        if (!short.TryParse(rawCurrent, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCurrent) ||
            !short.TryParse(rawTotal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTotal))
        {
            return false;
        }

        if (parsedCurrent < 1 || parsedTotal < 2 || parsedTotal > 48 || parsedCurrent > parsedTotal)
        {
            return false;
        }

        current = parsedCurrent;
        total = parsedTotal;
        return true;
    }

    private static string NormalizeForHash(string value)
    {
        var ascii = RemoveDiacritics(value).ToUpperInvariant();
        var alphanumeric = NonAlphaNumericRegex().Replace(ascii, " ");
        return MultipleWhitespaceRegex().Replace(alphanumeric, " ").Trim();
    }

    private static string RemoveDiacritics(string text)
    {
        var normalized = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);

        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(ch);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    [GeneratedRegex(@"(?i)\b(?:PARC(?:ELA)?\.?\s*)(\d{1,2})\s*(?:/|DE)\s*(\d{1,2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitParcelaRegex();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})\s*/\s*(\d{1,2})(?!\d|/\d)", RegexOptions.CultureInvariant)]
    private static partial Regex SlashInstallmentRegex();

    [GeneratedRegex(@"(?i)(?:\s*[-–]?\s*\bPARC(?:ELA)?\.?\s*\d{1,2}\s*(?:/|DE)\s*\d{1,2}\b|\s+\d{1,2}/\d{1,2}\s*$)", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingInstallmentSuffixRegex();

    [GeneratedRegex(@"(?i)\b(PAGAMENTO\s+(?:DE\s+)?FATURA|PAGTO\s+FATURA|PAGTO\s+CARTAO|FATURA\s+CARTAO|DEB\s+AUT\s+FATURA|PGTO\s+DEBITO\s+CONTA\s+CARTAO)\b", RegexOptions.CultureInvariant)]
    private static partial Regex BillPaymentDescriptionRegex();

    [GeneratedRegex(@"(?i)\b(PAGAMENTO|PAGTO|PGTO|PAYMENT|DEBITO\s+AUTOMATICO)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CardPaymentCreditDescriptionRegex();

    [GeneratedRegex(@"(?i)\b(TRANSFERENCIA|TRANSFER|TRANSF|PIX|TED|DOC|MESMA\s+TITULARIDADE|CONTA\s+PROPRIA)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TransferHintDescriptionRegex();

    [GeneratedRegex(@"[^A-Z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex MultipleWhitespaceRegex();
}
