using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Parabellum.Domain.Services;

namespace Parabellum.Infrastructure.Telemetry;

public sealed class RedactingJsonConsoleFormatter(TimeProvider? timeProvider = null) : ConsoleFormatter(FormatterName)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    public const string FormatterName = "parabellum-redacting-json";

    public override void Write<TState>(
        in LogEntry<TState> logEntry,
        IExternalScopeProvider? scopeProvider,
        TextWriter textWriter)
    {
        var rawMessage = logEntry.Formatter?.Invoke(logEntry.State, logEntry.Exception);
        if (string.IsNullOrEmpty(rawMessage) && logEntry.Exception is null)
        {
            return;
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("timestamp", _timeProvider.GetUtcNow().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
            writer.WriteString("level", logEntry.LogLevel.ToString());
            writer.WriteString("category", logEntry.Category);

            var currentActivity = Activity.Current;
            if (currentActivity is not null)
            {
                writer.WriteString("trace_id", currentActivity.TraceId.ToString());
                writer.WriteString("span_id", currentActivity.SpanId.ToString());
            }

            if (!string.IsNullOrEmpty(rawMessage))
            {
                writer.WriteString("message", SensitiveDataRedactor.Redact(rawMessage));
            }

            if (logEntry.Exception is not null)
            {
                writer.WriteString("exception_type", logEntry.Exception.GetType().FullName);
                writer.WriteString("exception", SensitiveDataRedactor.Redact(logEntry.Exception.ToString()));
            }

            if (scopeProvider is not null)
            {
                var scopeValues = new Dictionary<string, string>(StringComparer.Ordinal);
                scopeProvider.ForEachScope((scope, dict) =>
                {
                    if (scope is IEnumerable<KeyValuePair<string, object?>> kvps)
                    {
                        foreach (var kvp in kvps)
                        {
                            if (!string.Equals(kvp.Key, "{OriginalFormat}", StringComparison.Ordinal) && kvp.Value is not null)
                            {
                                dict[kvp.Key] = SensitiveDataRedactor.Redact(kvp.Value.ToString());
                            }
                        }
                    }
                }, scopeValues);

                if (scopeValues.Count > 0)
                {
                    writer.WritePropertyName("scope");
                    writer.WriteStartObject();
                    foreach (var kvp in scopeValues)
                    {
                        writer.WriteString(kvp.Key, kvp.Value);
                    }

                    writer.WriteEndObject();
                }
            }

            writer.WriteEndObject();
        }

        textWriter.WriteLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }
}
