using System.Text.RegularExpressions;

namespace Parabellum.Domain.Services;

public static partial class SensitiveDataRedactor
{
    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var output = BearerOrBasicTokenRegex().Replace(input, "$1 [REDACTED]");
        output = SupabaseSecretKeyRegex().Replace(output, "sb_secret_[REDACTED]");
        output = WebhookSecretRegex().Replace(output, "whsec_[REDACTED]");
        output = SecretHeaderOrKeyValueRegex().Replace(output, "$1=[REDACTED]");
        output = CpfFormattedRegex().Replace(output, "[REDACTED-CPF]");
        output = CnpjFormattedRegex().Replace(output, "[REDACTED-CNPJ]");
        output = LongDigitSequenceRegex().Replace(output, match =>
        {
            var digits = match.Value;
            return digits.Length <= 4
                ? digits
                : $"****{digits[^4..]}";
        });

        return output;
    }

    public static string? ExtractLastFourDigits(string? rawAccountOrCardNumber)
    {
        if (string.IsNullOrWhiteSpace(rawAccountOrCardNumber))
        {
            return null;
        }

        var digitsOnly = new string(rawAccountOrCardNumber.Where(char.IsDigit).ToArray());
        if (digitsOnly.Length == 0)
        {
            return null;
        }

        return digitsOnly.Length <= 4
            ? digitsOnly
            : digitsOnly[^4..];
    }

    public static string MaskIdentifier(string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return "[EMPTY]";
        }

        var trimmed = identifier.Trim();
        if (trimmed.Length <= 8)
        {
            return "****";
        }

        return $"{trimmed[..4]}...{trimmed[^4..]}";
    }

    [GeneratedRegex(@"(?i)\b(password|pwd|secret|client_secret|clientsecret|api[-_]?key|x-api-key|token|authorization)\s*[:=]\s*([^\s,;&""']+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretHeaderOrKeyValueRegex();

    [GeneratedRegex(@"(?i)\b(Bearer|Basic)\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.CultureInvariant)]
    private static partial Regex BearerOrBasicTokenRegex();

    [GeneratedRegex(@"\bsb_secret_[A-Za-z0-9\-_]+", RegexOptions.CultureInvariant)]
    private static partial Regex SupabaseSecretKeyRegex();

    [GeneratedRegex(@"\bwhsec_[A-Za-z0-9\-_]+", RegexOptions.CultureInvariant)]
    private static partial Regex WebhookSecretRegex();

    [GeneratedRegex(@"\b\d{3}\.\d{3}\.\d{3}-\d{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CpfFormattedRegex();

    [GeneratedRegex(@"\b\d{2}\.\d{3}\.\d{3}/\d{4}-\d{2}\b", RegexOptions.CultureInvariant)]
    private static partial Regex CnpjFormattedRegex();

    // Redacts standalone sequences of 9+ consecutive digits (unformatted CPF, CNPJ, full card/account numbers)
    // while leaving standard 8-digit YYYYMMDD dates and UUID segments (hex with letters/hyphens) intact.
    [GeneratedRegex(@"(?<![A-Za-z0-9-])\d{9,19}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)]
    private static partial Regex LongDigitSequenceRegex();
}
