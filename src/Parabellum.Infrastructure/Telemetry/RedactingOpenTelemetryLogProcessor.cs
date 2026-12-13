using OpenTelemetry;
using OpenTelemetry.Logs;
using Parabellum.Domain.Services;

namespace Parabellum.Infrastructure.Telemetry;

public sealed class RedactingOpenTelemetryLogProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        if (!string.IsNullOrEmpty(data.FormattedMessage))
        {
            data.FormattedMessage = SensitiveDataRedactor.Redact(data.FormattedMessage);
        }

        if (!string.IsNullOrEmpty(data.Body))
        {
            data.Body = SensitiveDataRedactor.Redact(data.Body);
        }

        if (data.Attributes is { Count: > 0 } attributes)
        {
            List<KeyValuePair<string, object?>>? updated = null;
            for (var i = 0; i < attributes.Count; i++)
            {
                var kvp = attributes[i];
                if (kvp.Value is string strValue)
                {
                    var redacted = SensitiveDataRedactor.Redact(strValue);
                    if (!string.Equals(redacted, strValue, StringComparison.Ordinal))
                    {
                        updated ??= [.. attributes];
                        updated[i] = new KeyValuePair<string, object?>(kvp.Key, redacted);
                    }
                }
            }

            if (updated is not null)
            {
                data.Attributes = updated;
            }
        }

        if (data.Exception is not null)
        {
            data.Exception = new RedactedException(
                data.Exception.GetType().FullName ?? data.Exception.GetType().Name,
                SensitiveDataRedactor.Redact(data.Exception.Message),
                SensitiveDataRedactor.Redact(data.Exception.StackTrace));
        }

        base.OnEnd(data);
    }

    private sealed class RedactedException(string originalType, string redactedMessage, string? redactedStackTrace)
        : Exception($"[{originalType}] {redactedMessage}")
    {
        public override string? StackTrace => redactedStackTrace;
    }
}
