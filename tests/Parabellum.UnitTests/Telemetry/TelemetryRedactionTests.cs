using System.Diagnostics;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Parabellum.Application.Pluggy;
using Parabellum.Infrastructure;
using Parabellum.Infrastructure.Telemetry;
using Xunit;

namespace Parabellum.UnitTests.Telemetry;

public sealed class TelemetryRedactionTests
{
    [Fact]
    public void RedactingOpenTelemetryLogProcessor_RedactsAttributesBodyFormattedMessageAndException()
    {
        var exported = new List<LogRecord>();
        using var loggerFactory = LoggerFactory.Create(logging =>
        {
            logging.AddOpenTelemetry(options =>
            {
                options.IncludeFormattedMessage = true;
                options.IncludeScopes = false;
                options.AddProcessor(new RedactingOpenTelemetryLogProcessor());
                options.AddProcessor(new SimpleLogRecordExportProcessor(new ListExporter(exported)));
            });
        });

        var logger = loggerFactory.CreateLogger("Parabellum.Test");
        var exception = new InvalidOperationException("Failed calling with {\"clientSecret\":\"top_secret_99\"} for 12345678901");
        logger.LogError(exception, "Request failed with payload {Payload}", "card 4111 1111 1111 4321");

        var record = Assert.Single(exported);
        Assert.NotNull(record.FormattedMessage);
        Assert.DoesNotContain("4111 1111 1111", record.FormattedMessage);

        Assert.NotNull(record.Attributes);
        var payloadAttr = record.Attributes.Single(kvp => kvp.Key == "Payload").Value?.ToString();
        Assert.NotNull(payloadAttr);
        Assert.DoesNotContain("4111 1111 1111", payloadAttr);
        Assert.Contains("****4321", payloadAttr);

        Assert.NotNull(record.Exception);
        Assert.DoesNotContain("top_secret_99", record.Exception.Message);
        Assert.DoesNotContain("12345678901", record.Exception.Message);
        Assert.Contains("[REDACTED-CPF]", record.Exception.Message);
    }

    [Fact]
    public void SanitizeHttpActivity_OverwritesUrlFullAndStripsQueryAndItemId()
    {
        using var activity = new Activity("HTTP GET");
        activity.SetTag("url.full", "https://api.pluggy.ai/items/a0922d6f-2007-4169-a181-b961500608db?after=secret_cursor");
        activity.SetTag("http.url", "https://api.pluggy.ai/items/a0922d6f-2007-4169-a181-b961500608db?after=secret_cursor");
        activity.SetTag("url.query", "after=secret_cursor");

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "https://api.pluggy.ai/items/a0922d6f-2007-4169-a181-b961500608db?after=secret_cursor");

        TelemetryRegistration.SanitizeHttpActivity(activity, request);

        Assert.Equal("https://api.pluggy.ai/items/{id}", activity.GetTagItem("url.full"));
        Assert.Equal("https://api.pluggy.ai/items/{id}", activity.GetTagItem("http.url"));
        Assert.Equal("/items/{id}", activity.GetTagItem("url.path"));
        Assert.Null(activity.GetTagItem("url.query"));
        Assert.Equal("GET /items/{id}", activity.DisplayName);
    }

    [Fact]
    public async Task PluggyHttpClient_EmitsNoHttpClientRequestUrlLogsAtInformationLevel()
    {
        var recordedLogs = new List<string>();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = "Host=localhost;Database=parabellum;Username=postgres;Password=postgres",
                ["Pluggy:BaseUrl"] = "https://api.pluggy.ai",
                ["Pluggy:ClientId"] = "client-id",
                ["Pluggy:ClientSecret"] = "client-secret",
                ["Pluggy:ItemIdsCsv"] = "a0922d6f-2007-4169-a181-b961500608db"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Information);
            logging.AddProvider(new CapturingLoggerProvider(recordedLogs));
        });
        services.AddParabellumInfrastructure(config, registerBackgroundWorkers: false);

        services.AddHttpClient("PluggyAuth").ConfigurePrimaryHttpMessageHandler(() => new StubHandler(
            """{"apiKey":"temp_key_1"}"""));
        services.AddHttpClient(nameof(IPluggyClient)).ConfigurePrimaryHttpMessageHandler(() => new StubHandler(
            """{"results":[],"next":null}"""));

        await using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<IPluggyClient>();

        await client.GetTransactionsAsync("acc-secret-id-123", fromDate: new DateOnly(2026, 12, 1));

        Assert.DoesNotContain(recordedLogs, line => line.Contains("acc-secret-id-123", StringComparison.Ordinal));
        Assert.DoesNotContain(recordedLogs, line => line.Contains("System.Net.Http.HttpClient", StringComparison.Ordinal));
    }

    private sealed class ListExporter(List<LogRecord> target) : BaseExporter<LogRecord>
    {
        public override ExportResult Export(in Batch<LogRecord> batch)
        {
            foreach (var record in batch)
            {
                target.Add(record);
            }

            return ExportResult.Success;
        }
    }

    private sealed class StubHandler(string jsonResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonResponse, System.Text.Encoding.UTF8, "application/json")
            });
    }

    private sealed class CapturingLoggerProvider(List<string> sink) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, sink);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(string category, List<string> sink) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => sink.Add($"[{logLevel}] {category}: {formatter(state, exception)}");
    }
}
