using SaaS.Api.Services;
using Xunit;

namespace SaaS.Api.Tests;
public class WhatsAppReminderTimingTests
{
    private static readonly DateTime Appointment=new(2026,12,22,8,0,0);
    [Fact] public void LembreteExatamenteDuasHorasAntes()
        => Assert.Equal(new DateTime(2026,12,22,6,0,0),WhatsAppBookingClock.ReminderDue(Appointment));

    [Theory]
    [InlineData(5,59,false)]
    [InlineData(6,0,true)]
    [InlineData(6,4,true)]
    [InlineData(6,5,false)]
    [InlineData(8,0,false)]
    public void JanelaDoDisparo(int hour,int minute,bool expected)
        => Assert.Equal(expected,WhatsAppBookingClock.ReminderIsDue(Appointment,new DateTime(2026,12,22,hour,minute,0)));

    [Fact] public void HorarioRespeitaViradaDoDia()
        => Assert.Equal(new DateTime(2026,12,21,23,0,0),WhatsAppBookingClock.ReminderDue(new DateTime(2026,12,22,1,0,0)));
}
