using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Parabellum.Domain.Services;
using Parabellum.Infrastructure.Telemetry;
using Xunit;

namespace Parabellum.UnitTests.Domain;

public sealed class SensitiveDataRedactorTests
{
    [Fact]
    public void Redact_MasksApiKeysBearerTokensSupabaseSecretsAndTaxIds()
    {
        var raw = "Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.secret X-API-KEY=pluggy_live_abc123 " +
                  "key=sb_secret_9876543210xyz webhook=whsec_abcdef0123456789 " +
                  "cpf=123.456.789-00 cnpj=12.345.678/0001-99 card=5432109876548670";

        var redacted = SensitiveDataRedactor.Redact(raw);

        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", redacted);
        Assert.DoesNotContain("pluggy_live_abc123", redacted);
        Assert.DoesNotContain("9876543210xyz", redacted);
        Assert.DoesNotContain("whsec_abcdef0123456789", redacted);
        Assert.DoesNotContain("123.456.789-00", redacted);
        Assert.DoesNotContain("12.345.678/0001-99", redacted);
        Assert.DoesNotContain("5432109876548670", redacted);
        Assert.Contains("****8670", redacted);
        Assert.Contains("[REDACTED-CPF]", redacted);
        Assert.Contains("[REDACTED-CNPJ]", redacted);
    }

    [Theory]
    [InlineData("""{"clientSecret": "super_secret_value"}""", "super_secret_value")]
    [InlineData("""{"password":"db_password_123","apiKey":"key_xyz"}""", "db_password_123")]
    [InlineData("client_secret=\"quoted_secret\"", "quoted_secret")]
    [InlineData("card 4111 1111 1111 1234", "4111 1111 1111")]
    [InlineData("card 4111-1111-1111-5678", "4111-1111-1111")]
    [InlineData("cpf=12345678901", "12345678901")]
    [InlineData("cpf=12345678901", "8901")]
    [InlineData("cnpj=12345678000199", "0199")]
    public void Redact_MasksJsonSecretsGroupedCardNumbersAndUnformattedCpfCnpj(string input, string forbiddenSubstring)
    {
        var redacted = SensitiveDataRedactor.Redact(input);
        Assert.DoesNotContain(forbiddenSubstring, redacted);
    }

    [Theory]
    [InlineData("/items/a0922d6f-2007-4169-a181-b961500608db", "/items/{id}")]
    [InlineData("/accounts/acc-123/transactions", "/accounts/{id}/transactions")]
    [InlineData("/bills/bill-456", "/bills/{id}")]
    [InlineData("/v2/transactions", "/v2/transactions")]
    [InlineData("/auth", "/auth")]
    public void SanitizeUrlPathTemplate_ReplacesResourceIdentifiers(string path, string expected)
    {
        Assert.Equal(expected, SensitiveDataRedactor.SanitizeUrlPathTemplate(path));
    }

    [Theory]
    [InlineData("xxxx8670", "8670")]
    [InlineData("00012345-6", "3456")]
    [InlineData("981", "981")]
    [InlineData("****", null)]
    [InlineData(null, null)]
    public void ExtractLastFourDigits_ExtractsOnlyTrailingDigits(string? input, string? expected)
    {
        var actual = SensitiveDataRedactor.ExtractLastFourDigits(input);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void MaskIdentifier_PreservesEdgesOnly()
    {
        var masked = SensitiveDataRedactor.MaskIdentifier("a0922d6f-2007-4169-a181-b961500608db");
        Assert.Equal("a092...08db", masked);
    }

    [Fact]
    public void RedactingJsonConsoleFormatter_EmitsSingleLineJson_AndScrubsSecretsAndCpf()
    {
        var formatter = new RedactingJsonConsoleFormatter();
        var logEntry = new LogEntry<string>(
            LogLevel.Information,
            "Parabellum.Sync",
            new EventId(1, "Sync"),
            "Failed call with X-API-KEY=secret_pluggy_token for CPF 123.456.789-00",
            exception: null,
            formatter: static (state, _) => state);

        using var writer = new StringWriter();
        formatter.Write(in logEntry, scopeProvider: null, writer);

        var line = writer.ToString().Trim();
        Assert.StartsWith("{", line);
        Assert.EndsWith("}", line);
        Assert.DoesNotContain("secret_pluggy_token", line);
        Assert.DoesNotContain("123.456.789-00", line);
        Assert.Contains("[REDACTED]", line);
        Assert.Contains("[REDACTED-CPF]", line);
    }
}
