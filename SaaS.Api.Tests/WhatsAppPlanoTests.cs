using SaaS.Domain.Rules;
using SaaS.Api.Controllers;
using Microsoft.AspNetCore.Authorization;
using System.Reflection;
using Xunit;

namespace SaaS.Api.Tests;

public class WhatsAppPlanoTests
{
    [Theory]
    [InlineData("INTERMEDIARIO",true,1000)]
    [InlineData("PREMIUM",true,2200)]
    [InlineData("ESSENCIAL",true,0)]
    [InlineData("GRATIS",true,0)]
    [InlineData("SEM_PLANO",true,0)]
    [InlineData("PREMIUM",false,0)]
    [InlineData("INTERMEDIARIO",false,0)]
    public void FranquiaDependeDoPlanoAtivo(string plano,bool ativo,int esperado)
        =>Assert.Equal(esperado,WhatsAppPlano.LimiteMensal(plano,ativo));

    [Theory]
    [InlineData("PREMIUM",true,440)]
    [InlineData("INTERMEDIARIO",true,0)]
    [InlineData("PREMIUM",false,0)]
    public void TetoMarketing(string plano,bool ativo,int esperado)
        =>Assert.Equal(esperado,WhatsAppPlano.LimiteMarketing(plano,ativo));

    [Theory]
    [InlineData(1000,0,0,0,true,false)]
    [InlineData(2200,440,430,430,true,true)]
    [InlineData(2200,440,440,440,true,false)]
    [InlineData(2200,440,2191,0,true,false)]
    [InlineData(2200,440,2199,440,false,true)]
    [InlineData(2200,440,2200,440,false,false)]
    public void ConsumoRespeitaAmbosTetos(int total,int marketing,long usados,long usadosMarketing,bool promocional,bool esperado)
        =>Assert.Equal(esperado,WhatsAppPlano.PodeConsumir(total,marketing,usados,usadosMarketing,promocional));

    [Fact]
    public void CompetenciaViraAMeiaNoiteDeSaoPaulo()
    {
        Assert.Equal(new DateOnly(2026,12,1),WhatsAppPlano.Competencia(new DateTimeOffset(2027,1,1,2,59,59,TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2027,1,1),WhatsAppPlano.Competencia(new DateTimeOffset(2027,1,1,3,0,0,TimeSpan.Zero)));
    }

    [Fact]
    public void GerenciamentoRestritoAosTitulares()
    {
        var auth=typeof(WhatsappBusinessController).GetCustomAttribute<AuthorizeAttribute>();
        Assert.NotNull(auth);
        Assert.Equal(new[]{"AUTONOMO","EMPRESA"},auth!.Roles!.Split(',').OrderBy(x=>x).ToArray());
    }
}
