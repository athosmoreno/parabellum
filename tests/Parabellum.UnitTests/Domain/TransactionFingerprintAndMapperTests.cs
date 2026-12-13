using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Infrastructure.Pluggy;
using Xunit;

namespace Parabellum.UnitTests.Domain;

public sealed class TransactionFingerprintAndMapperTests
{
    [Theory]
    [InlineData("credit_card", 120.50, "DEBIT", -120.50)]
    [InlineData("credit_card", -2500.00, "CREDIT", 2500.00)]
    [InlineData("checking", -45.30, "DEBIT", -45.30)]
    [InlineData("checking", 12500.00, "CREDIT", 12500.00)]
    [InlineData("credit_card", 89.90, null, -89.90)]
    public void NormalizeSignedAmount_NormalizesPluggyBankAndCreditCardConventions(
        string accountType,
        decimal rawAmount,
        string? pluggyType,
        decimal expectedSignedAmount)
    {
        var actual = PluggyRecordMapper.NormalizeSignedAmount(accountType, rawAmount, pluggyType);
        Assert.Equal(expectedSignedAmount, actual);
    }

    [Fact]
    public void DetectInstallments_PrefersCreditCardMetadataWhenValid()
    {
        var (current, total) = TransactionFingerprint.DetectInstallments(
            metadataCurrent: 3,
            metadataTotal: 10,
            description: "COMPRA SEM TEXTO DE PARCELA",
            businessDate: new DateOnly(2026, 12, 12));

        Assert.Equal((short)3, current);
        Assert.Equal((short)10, total);
    }

    [Theory]
    [InlineData("LOJA ABC PARC 02/06", 2, 6)]
    [InlineData("MERCADOLIVRE Parcela 4 de 12", 4, 12)]
    [InlineData("MP*MAGALU 01/03", 1, 3)]
    public void DetectInstallments_ExtractsFromBrazilianDescriptions(
        string description,
        short expectedCurrent,
        short expectedTotal)
    {
        var (current, total) = TransactionFingerprint.DetectInstallments(
            metadataCurrent: null,
            metadataTotal: null,
            description: description,
            businessDate: new DateOnly(2026, 12, 10));

        Assert.Equal(expectedCurrent, current);
        Assert.Equal(expectedTotal, total);
    }

    [Fact]
    public void DetectInstallments_IgnoresDateTokenMatchingTransactionDayAndMonth()
    {
        var (current, total) = TransactionFingerprint.DetectInstallments(
            metadataCurrent: null,
            metadataTotal: null,
            description: "PADARIA DO BAIRRO 12/12",
            businessDate: new DateOnly(2026, 12, 12));

        Assert.Null(current);
        Assert.Null(total);
    }

    [Theory]
    [InlineData("checking", -2500.00, "PAGAMENTO FATURA CARTAO NUBANK", null, "bill_payment")]
    [InlineData("credit_card", 2500.00, "PAGAMENTO RECEBIDO", null, "bill_payment")]
    [InlineData("credit_card", 45.00, "ESTORNO COMPRA IFOOD", null, "refund")]
    [InlineData("credit_card", 120.00, "CREDITO LOJA AMAZON", null, "refund")]
    [InlineData("credit_card", -68.90, "IFD*IFOOD BR", null, "expense")]
    [InlineData("checking", 12500.00, "CREDITO SALARIO", null, "income")]
    public void ClassifyInitialFlowType_PreventsDoubleCountingBillPaymentsAndRefunds(
        string accountType,
        decimal signedAmount,
        string description,
        string? operationType,
        string expectedFlowType)
    {
        var actual = TransactionFingerprint.ClassifyInitialFlowType(accountType, signedAmount, description, operationType);
        Assert.Equal(expectedFlowType, actual);
    }

    [Theory]
    [InlineData("PIX ENVIADO FULANO", null, null, true)]
    [InlineData("TED RECEBIDA", null, null, true)]
    [InlineData("CREDITO", "Banco", "SAME_OWNERSHIP_TRANSFER", true)]
    [InlineData("SALARIO EMPRESA LTDA", "Empresa", null, false)]
    [InlineData("ALUGUEL APARTAMENTO", "Imobiliaria", null, false)]
    public void HasTransferHint_RequiresExplicitTransferCue(
        string description,
        string? merchant,
        string? operationType,
        bool expected)
    {
        Assert.Equal(expected, TransactionFingerprint.HasTransferHint(description, merchant, operationType));
    }

    [Fact]
    public void DetermineBillStatus_MarksHistoricalBillBeforeActiveCycleAsPaid_EvenWithoutSyncedPayment()
    {
        var oldBill = new Parabellum.Application.Pluggy.PluggyBillDto(
            "bill-old",
            DueDate: new DateOnly(2026, 10, 25),
            ClosingDate: new DateOnly(2026, 10, 18),
            TotalAmount: 1800m,
            CurrencyCode: "BRL",
            MinimumPaymentAmount: 270m);

        var status = PluggyRecordMapper.DetermineBillStatus(
            oldBill,
            activeAccountDueDate: new DateOnly(2026, 12, 25),
            currentAccountBalance: 900m,
            hasPaymentMatched: false,
            todayInSaoPaulo: new DateOnly(2026, 12, 12));

        Assert.Equal("paid", status);
    }

    [Fact]
    public void DetermineBillStatus_MarksCurrentPastDueBillAsOverdue_WhenUnpaid()
    {
        var currentBill = new Parabellum.Application.Pluggy.PluggyBillDto(
            "bill-cur",
            DueDate: new DateOnly(2026, 12, 10),
            ClosingDate: new DateOnly(2026, 12, 3),
            TotalAmount: 1800m,
            CurrencyCode: "BRL",
            MinimumPaymentAmount: 270m);

        var status = PluggyRecordMapper.DetermineBillStatus(
            currentBill,
            activeAccountDueDate: new DateOnly(2026, 12, 10),
            currentAccountBalance: 1800m,
            hasPaymentMatched: false,
            todayInSaoPaulo: new DateOnly(2026, 12, 12));

        Assert.Equal("overdue", status);
    }

    [Fact]
    public void ParseFlexibleTimestamp_PreservesSaoPauloBusinessDateForBareDatesAndLateUtcTimestamps()
    {
        // Bare YYYY-MM-DD must not shift to 2026-05-09 when converted to America/Sao_Paulo (-03:00)
        var bareParsed = PluggyHttpClient.ParseFlexibleTimestamp("2026-05-10");
        Assert.NotNull(bareParsed);
        Assert.Equal(new DateOnly(2026, 5, 10), BrazilTime.ToBusinessDate(bareParsed.Value));

        // 01:30 UTC on May 11 is 22:30 on May 10 in America/Sao_Paulo (-03:00)
        var lateUtcParsed = PluggyHttpClient.ParseFlexibleTimestamp("2026-05-11T01:30:00Z");
        Assert.NotNull(lateUtcParsed);
        Assert.Equal(new DateOnly(2026, 5, 10), BrazilTime.ToBusinessDate(lateUtcParsed.Value));
    }
}
