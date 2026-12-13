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
        output = SecretJsonKeyValueRegex().Replace(output, "\"$1\":\"[REDACTED]\"");
        output = SecretHeaderOrKeyValueRegex().Replace(output, "$1=[REDACTED]");
        output = CpfFormattedRegex().Replace(output, "[REDACTED-CPF]");
        output = CnpjFormattedRegex().Replace(output, "[REDACTED-CNPJ]");
        output = GroupedCardNumberRegex().Replace(output, match =>
        {
            var digits = new string(match.Value.Where(char.IsDigit).ToArray());
            return digits.Length >= 13 && digits.Length <= 19
                ? $"****{digits[^4..]}"
                : match.Value;
        });
        output = LongDigitSequenceRegex().Replace(output, match =>
        {
            var digits = match.Value;
            if (digits.Length == 11)
            {
                return "[REDACTED-CPF]";
            }

            if (digits.Length == 14)
            {
                return "[REDACTED-CNPJ]";
            }

            return digits.Length <= 4
                ? digits
                : $"****{digits[^4..]}";
        });

        return output;
    }

    public static string SanitizeUrlPathTemplate(string? absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath))
        {
            return "/";
        }

        var segments = absolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return "/";
        }

        // Known Pluggy resource paths with identifiers in segments: /items/{id}, /bills/{id}, /accounts/{id}
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i] is "items" or "accounts" or "bills" or "transactions")
            {
                segments[i + 1] = "{id}";
            }
        }

        return "/" + string.Join('/', segments);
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

    [GeneratedRegex(@"(?i)""(password|pwd|secret|client_secret|clientsecret|api[-_]?key|x-api-key|token|authorization)""\s*:\s*""([^""]*)""", RegexOptions.CultureInvariant)]
    private static partial Regex SecretJsonKeyValueRegex();

    [GeneratedRegex(@"(?i)\b(password|pwd|secret|client_secret|clientsecret|api[-_]?key|x-api-key|token|authorization)\s*[:=]\s*""?([^\s,;&""']+)""?", RegexOptions.CultureInvariant)]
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

    // Redacts card/account digit groups separated by spaces or hyphens (e.g. "4111 1111 1111 1111" or "4111-1111-1111-1111").
    [GeneratedRegex(@"(?<![A-Za-z0-9])\d{4}(?:[ -]\d{4}){2,3}(?:[ -]\d{1,4})?(?![A-Za-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex GroupedCardNumberRegex();

    // Redacts standalone sequences of 9+ consecutive digits (unformatted CPF = 11 digits redacted completely,
    // unformatted CNPJ = 14 digits redacted completely, full card/account numbers keep last 4 digits only)
    // while leaving standard 8-digit YYYYMMDD dates and UUID segments (hex with letters/hyphens) intact.
    [GeneratedRegex(@"(?<![A-Za-z0-9-])\d{9,19}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)]
    private static partial Regex LongDigitSequenceRegex();
}
