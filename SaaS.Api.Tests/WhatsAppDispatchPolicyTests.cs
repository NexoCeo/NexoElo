using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SaaS.Api.Services;
using Xunit;

namespace SaaS.Api.Tests;

public class WhatsAppDispatchPolicyTests
{
    private static IConfiguration Config(bool enabled=true,bool test=false,int owner=20,bool all=false)
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["WhatsApp:Enabled"]="true",
            ["WhatsApp:CommercialSendingEnabled"]=enabled.ToString(),
            ["WhatsApp:DispatchAllowedUserId"]=owner.ToString(),
            ["WhatsApp:DispatchAllTenants"]=all.ToString(),
            ["WhatsApp:TestMode:Enabled"]=test.ToString(),
            ["WhatsApp:TestMode:AllowedUserId"]="20",
            ["WhatsApp:TestMode:WabaId"]="123",
            ["WhatsApp:TestMode:PhoneNumberId"]="456",
            ["WhatsApp:TestMode:Recipient"]="5511999999999",
            ["WhatsApp:UtilityCostCeilingBrl"]="1",
            ["WhatsApp:MarketingCostCeilingBrl"]="1"
        }).Build();

    [Fact] public void DesligadoNaoEnvia()
        => Assert.False(WhatsAppDispatchPolicy.RecipientAllowed(Config(enabled:false),20,"123","456","5511988888888"));

    [Fact] public void ComercialPermiteClienteRealMasNaoOutroTitular()
    {
        var config=Config();
        Assert.True(WhatsAppDispatchPolicy.RecipientAllowed(config,20,"123","456","5511988888888"));
        Assert.False(WhatsAppDispatchPolicy.RecipientAllowed(config,21,"123","456","5511988888888"));
        Assert.True(WhatsAppDispatchPolicy.CommercialAvailable(config,20));
    }

    [Fact] public void HomologacaoNaoPodeEscaparDoDestinatarioNemDaConta()
    {
        var config=Config(test:true);
        Assert.True(WhatsAppDispatchPolicy.RecipientAllowed(config,20,"123","456","5511999999999"));
        Assert.False(WhatsAppDispatchPolicy.RecipientAllowed(config,20,"123","456","5511988888888"));
        Assert.False(WhatsAppDispatchPolicy.RecipientAllowed(config,20,"123","789","5511999999999"));
        Assert.False(WhatsAppDispatchPolicy.CommercialAvailable(config,20));
    }

    [Fact] public void TodosTitularesExigeLiberacaoExplicita()
    {
        Assert.False(WhatsAppDispatchPolicy.OwnerAllowed(Config(owner:0),20));
        Assert.True(WhatsAppDispatchPolicy.OwnerAllowed(Config(owner:0,all:true),21));
        Assert.False(WhatsAppDispatchPolicy.OwnerAllowed(Config(owner:0,all:true,test:true),21));
        Assert.False(WhatsAppDispatchPolicy.OwnerAllowed(Config(owner:20,all:true),21));
    }

    [Fact] public void RejeicaoDeConfirmacaoNaoBloqueiaOutrosModelos()
    {
        var remote=WhatsAppTemplateCatalog.All.Select(m=>new
        {
            name=m.Name,language="pt_BR",status=m.Key=="confirmacao"?"REJECTED":"APPROVED",category=m.Category,
            components=new[]{new {type="BODY",text=m.Body}}
        });
        using var response=JsonDocument.Parse(JsonSerializer.Serialize(remote));
        foreach(var model in WhatsAppTemplateCatalog.All)
            Assert.Equal(model.Key!="confirmacao",WhatsAppTemplateDispatch.IsApproved(response.RootElement,model));
    }

    [Fact] public void ModeloAprovadoComTextoDivergenteNaoEnvia()
    {
        var model=WhatsAppTemplateCatalog.Find("confirmacao")!;
        using var response=JsonDocument.Parse(JsonSerializer.Serialize(new[]{new
        {
            name=model.Name,language="pt_BR",status="APPROVED",category=model.Category,
            components=new[]{new {type="BODY",text="Outro texto"}}
        }}));
        Assert.False(WhatsAppTemplateDispatch.IsApproved(response.RootElement,model));
    }
}
