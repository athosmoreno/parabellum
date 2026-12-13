namespace Parabellum.Domain.Services;

public static class BrazilTime
{
    public const string IanaTimeZoneId = "America/Sao_Paulo";
    private const string WindowsFallbackTimeZoneId = "E. South America Standard Time";

    public static TimeZoneInfo SaoPauloTimeZone { get; } = ResolveTimeZone();

    public static TimeZoneInfo ResolveTimeZone(string? configuredTimeZoneId = null)
    {
        var targetId = string.IsNullOrWhiteSpace(configuredTimeZoneId)
            ? IanaTimeZoneId
            : configuredTimeZoneId.Trim();

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(targetId);
        }
        catch (TimeZoneNotFoundException) when (string.Equals(targetId, IanaTimeZoneId, StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.FindSystemTimeZoneById(WindowsFallbackTimeZoneId);
        }
    }

    public static DateTimeOffset ToSaoPaulo(DateTimeOffset utcOrOffset)
        => TimeZoneInfo.ConvertTime(utcOrOffset, SaoPauloTimeZone);

    public static DateOnly ToBusinessDate(DateTimeOffset timestamp)
    {
        var local = ToSaoPaulo(timestamp);
        return DateOnly.FromDateTime(local.DateTime);
    }

    public static DateOnly TodayInSaoPaulo(TimeProvider? timeProvider = null)
    {
        var nowUtc = (timeProvider ?? TimeProvider.System).GetUtcNow();
        return ToBusinessDate(nowUtc);
    }
}
