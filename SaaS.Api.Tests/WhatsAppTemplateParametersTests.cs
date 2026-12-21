using SaaS.Api.Services;
using Xunit;

namespace SaaS.Api.Tests;

public class WhatsAppTemplateParametersTests
{
    [Theory]
    [InlineData("CLIENTE TESTE","Cliente Teste")]
    [InlineData("BELEZA +","Beleza +")]
    [InlineData("JOÃO DA SILVA","João da Silva")]
    [InlineData("maria dos santos","Maria dos Santos")]
    [InlineData("Maria DA SILVA","Maria da Silva")]
    [InlineData("NexoCeo","NexoCeo")]
    [InlineData("NexoElo","NexoElo")]
    [InlineData("ANA-MARIA","Ana-Maria")]
    public void FormataNomesSemPerderAcentosOuMarca(string value,string expected)
        => Assert.Equal(expected,WhatsAppTemplateDispatch.FormatDisplayName(value));

    [Theory]
    [InlineData("confirmacao")]
    [InlineData("cancelamento")]
    [InlineData("reagendamento")]
    [InlineData("lembrete")]
    public void UsaNomesFormatadosEHorarioLocalDaAgenda(string model)
    {
        var booking=new DateTime(2026,12,22,8,0,0,DateTimeKind.Unspecified);
        var values=WhatsAppTemplateDispatch.Parameters(model,"  CLIENTE   TESTE  ","BELEZA +","Escova e prancha",booking);
        Assert.Equal(new[]{"Cliente Teste","Escova e prancha","Beleza +","22/12/2026","08:00"},values);
    }

    [Fact] public void RecuperacaoTambemFormataNomes()
        => Assert.Equal(new[]{"Cliente Teste","Beleza +"},WhatsAppTemplateDispatch.Parameters("recuperacao","CLIENTE TESTE","BELEZA +",null,null));

    [Fact] public void HorarioDaAgendaNaoMudaDeDia()
    {
        var values=WhatsAppTemplateDispatch.Parameters("confirmacao","Pedro","NexoCeo","Corte",new DateTime(2026,12,22,0,30,0));
        Assert.Equal("22/12/2026",values[3]);
        Assert.Equal("00:30",values[4]);
    }

    [Fact] public void RelogioDeElegibilidadeUsaHoraLocal()
    {
        var now=WhatsAppBookingClock.FromInstant(new DateTimeOffset(2026,12,22,11,0,0,TimeSpan.Zero));
        Assert.Equal(new DateTime(2026,12,22,8,0,0),now);
        Assert.Equal(DateTimeKind.Unspecified,now.Kind);
    }
}
