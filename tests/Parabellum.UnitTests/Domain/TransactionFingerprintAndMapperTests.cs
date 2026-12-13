using System.Diagnostics.Metrics;
using Parabellum.Application.Pluggy;
using Parabellum.Application.Sync;
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;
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

    [Theory]
    [InlineData("INVESTMENT", "FIXED_INCOME", "investment")]
    [InlineData("BANK", "INVESTMENT", "investment")]
    [InlineData("LOAN", "PERSONAL_LOAN", "loan")]
    [InlineData("BANK", "LOAN_ACCOUNT", "loan")]
    [InlineData("CREDIT", "CREDIT_CARD", "credit_card")]
    [InlineData("BANK", "CHECKING_ACCOUNT", "checking")]
    public void MapAccountType_ClassifiesInvestmentsAndLoansSeparatelyFromChecking(
        string rawType,
        string rawSubtype,
        string expected)
    {
        Assert.Equal(expected, PluggyRecordMapper.MapAccountType(rawType, rawSubtype));
    }

    [Theory]
    [InlineData("investment", 5000.00, "RENDIMENTO CDB", "non_cashflow")]
    [InlineData("loan", -1200.00, "PARCELA EMPRESTIMO", "non_cashflow")]
    [InlineData("other", 100.00, "CREDITO DIVERSO", "non_cashflow")]
    public void ClassifyInitialFlowType_MarksInvestmentAndLoanAsNonCashflow(
        string accountType,
        decimal signedAmount,
        string description,
        string expected)
    {
        Assert.Equal(expected, TransactionFingerprint.ClassifyInitialFlowType(accountType, signedAmount, description, null));
    }

    [Fact]
    public void IsItemHealthyForSync_RejectsExpiredConsentAndErrorCode()
    {
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        var expired = new PluggyItemDto("item-1", "Banco", "UPDATED", "SUCCESS", now, now.AddMinutes(-1), null, null);
        var errored = new PluggyItemDto("item-2", "Banco", "UPDATED", "SUCCESS", now, now.AddDays(30), "SOME_ERR", "msg");
        var healthy = new PluggyItemDto("item-3", "Banco", "UPDATED", "SUCCESS", now, now.AddDays(30), null, null);

        Assert.False(PluggyRecordMapper.IsItemHealthyForSync(expired, now));
        Assert.False(PluggyRecordMapper.IsItemHealthyForSync(errored, now));
        Assert.True(PluggyRecordMapper.IsItemHealthyForSync(healthy, now));
    }

    [Fact]
    public void DetermineBillStatus_DoesNotMarkNullTotalAmountBillAsPaid()
    {
        var bill = new PluggyBillDto("bill-null", new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 3), null, "BRL", null);
        var status = PluggyRecordMapper.DetermineBillStatus(
            bill,
            activeAccountDueDate: new DateOnly(2026, 12, 10),
            currentAccountBalance: 1000m,
            hasPaymentMatched: false,
            todayInSaoPaulo: new DateOnly(2026, 12, 12));

        Assert.Equal("overdue", status);
    }

    [Fact]
    public void LastSuccessfulSyncAgeSeconds_UsesConfiguredTimeProvider()
    {
        var syncTime = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var fakeTime = new FixedTimeProvider(syncTime.AddSeconds(42));
        ParabellumDiagnostics.ConfigureTimeProvider(fakeTime);
        ParabellumDiagnostics.RecordSuccessfulSyncTimestamp(syncTime);

        try
        {
            double? observed = null;
            using var listener = new MeterListener();
            listener.InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Name == "parabellum.sync.last_success_age_seconds")
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            };
            listener.SetMeasurementEventCallback<double>((instrument, measurement, _, _) =>
            {
                if (instrument.Name == "parabellum.sync.last_success_age_seconds")
                {
                    observed = measurement;
                }
            });
            listener.Start();
            listener.RecordObservableInstruments();

            Assert.Equal(42d, observed);
        }
        finally
        {
            ParabellumDiagnostics.ConfigureTimeProvider(TimeProvider.System);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
