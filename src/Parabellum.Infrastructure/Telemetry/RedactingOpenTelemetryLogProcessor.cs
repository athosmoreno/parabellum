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

        base.OnEnd(data);
    }
}
