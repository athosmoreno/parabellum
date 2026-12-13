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
