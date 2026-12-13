using System.Diagnostics;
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
using Parabellum.Domain.Services;
using Parabellum.Domain.Telemetry;

namespace Parabellum.Infrastructure.Telemetry;

public static class TelemetryRegistration
{
    public static IHostApplicationBuilder AddParabellumTelemetry(this IHostApplicationBuilder builder)
    {
        ParabellumDiagnostics.ConfigureTimeProvider(TimeProvider.System);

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

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: telemetryOptions.ServiceName,
                serviceVersion: ParabellumDiagnostics.InstrumentationVersion))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(ParabellumDiagnostics.InstrumentationName)
                    .AddSource("Npgsql")
                    .AddHttpClientInstrumentation(http =>
                    {
                        http.RecordException = false;
                        http.FilterHttpRequestMessage = _ => true;
                        http.EnrichWithHttpRequestMessage = SanitizeHttpActivity;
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
            // Scopes are disabled on the OTLP log exporter because LogRecord.ForEachScope is read-only
            // and cannot be mutated by a BaseProcessor; stdout JSON formatter still redacts and emits scopes.
            logs.IncludeScopes = false;
            logs.AddProcessor(new RedactingOpenTelemetryLogProcessor());

            if (otlpEndpoint is not null)
            {
                logs.AddOtlpExporter(exporter => ConfigureOtlp(exporter, otlpEndpoint, telemetryOptions.OtlpHeaders));
            }
        });

        return builder;
    }

    internal static void SanitizeHttpActivity(Activity activity, HttpRequestMessage request)
    {
        if (request.RequestUri is null)
        {
            return;
        }

        var templatedPath = SensitiveDataRedactor.SanitizeUrlPathTemplate(request.RequestUri.AbsolutePath);
        var sanitizedOriginAndPath = $"{request.RequestUri.Scheme}://{request.RequestUri.Authority}{templatedPath}";

        // Overwrite/remove default OpenTelemetry tags that carry literal itemIds or query strings (cursors, accountIds).
        activity.SetTag("url.full", sanitizedOriginAndPath);
        activity.SetTag("http.url", sanitizedOriginAndPath);
        activity.SetTag("url.path", templatedPath);
        activity.SetTag("url.query", null);
        activity.SetTag("url.path_sanitized", templatedPath);
        activity.DisplayName = $"{request.Method} {templatedPath}";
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
