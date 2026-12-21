namespace SaaS.Api.Services;

// Scheduling timestamps are local wall-clock values, unlike queue timestamps (timestamptz).
public static class WhatsAppBookingClock
{
    public const int ReminderLeadHours=2;
    public const int ReminderGraceMinutes=5;
    public const int BookingEventMaxAgeMinutes=10;
    public static DateTime ReminderDue(DateTime bookingLocal)=>bookingLocal.AddHours(-ReminderLeadHours);
    public static bool ReminderIsDue(DateTime bookingLocal,DateTime nowLocal)
    {
        var due=ReminderDue(bookingLocal);
        return nowLocal>=due && nowLocal<due.AddMinutes(ReminderGraceMinutes);
    }

    public static DateTime FromInstant(DateTimeOffset instant)
    {
        var local=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instant,"America/Sao_Paulo");
        return DateTime.SpecifyKind(local.DateTime,DateTimeKind.Unspecified);
    }

    public static DateTime Now()=>FromInstant(DateTimeOffset.UtcNow);
}
