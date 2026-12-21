namespace SaaS.Api.Services;

// Scheduling timestamps are local wall-clock values, unlike queue timestamps (timestamptz).
public static class WhatsAppBookingClock
{
    public static DateTime FromInstant(DateTimeOffset instant)
    {
        var local=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instant,"America/Sao_Paulo");
        return DateTime.SpecifyKind(local.DateTime,DateTimeKind.Unspecified);
    }

    public static DateTime Now()=>FromInstant(DateTimeOffset.UtcNow);
}
