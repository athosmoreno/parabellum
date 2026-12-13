using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Parabellum.Application.Configuration;
using Parabellum.Domain.Telemetry;

namespace Parabellum.Infrastructure.Telemetry;

public static class TelemetryRegistration
{
    public static IHostApplicationBuilder AddParabellumTelemetry(this IHostApplicationBuilder builder)
    {
        var telemetryOptions = builder.Configuration
            .GetSection(TelemetryOptions.SectionName)
            .Get<TelemetryOptions>() ?? new TelemetryOptions();

        builder.Logging.ClearProviders();
        builder.Logging.Configure(options =>
        {
            options.ActivityTrackingOptions =
                ActivityTrackingOptions.TraceId |
                ActivityTrackingOptions.SpanId;
        });

        // Always write redacted structured JSON logs to container stdout so `docker compose logs` works
        // safely even when OpenObserve or another OTLP backend is offline.
        builder.Logging
            .AddConsole(options => options.FormatterName = RedactingJsonConsoleFormatter.FormatterName)
            .AddConsoleFormatter<RedactingJsonConsoleFormatter, ConsoleFormatterOptions>();

        var otlpEndpoint = !string.IsNullOrWhiteSpace(telemetryOptions.OtlpEndpoint) &&
                           Uri.TryCreate(telemetryOptions.OtlpEndpoint, UriKind.Absolute, out var parsedEndpoint)
            ? parsedEndpoint
            : null;

        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: telemetryOptions.ServiceName,
                serviceVersion: ParabellumDiagnostics.InstrumentationVersion))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(ParabellumDiagnostics.InstrumentationName)
                    .AddHttpClientInstrumentation(http =>
                    {
                        http.RecordException = false;
                        http.FilterHttpRequestMessage = _ => true;
                        http.EnrichWithHttpRequestMessage = (activity, request) =>
                        {
                            // Strip query parameters from recorded URLs so opaque cursors or IDs do not leak into trace spans
                            if (request.RequestUri is not null)
                            {
                                activity.SetTag("url.path_sanitized", request.RequestUri.AbsolutePath);
                            }
                        };
                    });

                if (otlpEndpoint is not null)
                {
                    tracing.AddOtlpExporter(exporter => ConfigureOtlp(exporter, otlpEndpoint, telemetryOptions.OtlpHeaders));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(ParabellumDiagnostics.InstrumentationName)
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (otlpEndpoint is not null)
                {
                    metrics.AddOtlpExporter(exporter => ConfigureOtlp(exporter, otlpEndpoint, telemetryOptions.OtlpHeaders));
                }
            });

        builder.Logging.AddOpenTelemetry(logs =>
        {
            logs.IncludeFormattedMessage = true;
            logs.IncludeScopes = true;
            logs.AddProcessor(new RedactingOpenTelemetryLogProcessor());

            if (otlpEndpoint is not null)
            {
                logs.AddOtlpExporter(exporter => ConfigureOtlp(exporter, otlpEndpoint, telemetryOptions.OtlpHeaders));
            }
        });

        _ = otel;
        return builder;
    }

    private static void ConfigureOtlp(OtlpExporterOptions exporter, Uri endpoint, string? headers)
    {
        exporter.Endpoint = endpoint;
        if (!string.IsNullOrWhiteSpace(headers))
        {
            exporter.Headers = headers;
        }
    }
}
