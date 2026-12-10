using Microsoft.Extensions.Configuration;
using SaaS.Api.Services;
using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace SaaS.Api.Tests;

public class AsaasAgendamentosTests
{
    private static AsaasAgendamentos Criar(string ambiente="sandbox")=>new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string,string?> {
            ["Asaas:Ambiente"]=ambiente, ["Asaas:EncryptionKey"]=Convert.ToBase64String(new byte[32]),
            ["Asaas:WebhookSecret"]=new string('a',64)
        }).Build());

    [Fact]
    public void CifraCredencialVinculadaAoRecebedorEAoAmbiente()
    {
        var service=Criar();
        var cipher=service.Cifrar("chave-ficticia",20);
        Assert.DoesNotContain("chave-ficticia",cipher);
        Assert.Equal("chave-ficticia",service.Decifrar(cipher,20));
        Assert.NotEqual(cipher,service.Cifrar("chave-ficticia",20));
        Assert.ThrowsAny<CryptographicException>(()=>service.Decifrar(cipher,21));
        Assert.ThrowsAny<CryptographicException>(()=>Criar("producao").Decifrar(cipher,20));
    }

    [Fact]
    public void CadastroCifradoNaoPodeSerConfundidoComCredencial()
    {
        var service=Criar();
        var cipher=service.Cifrar("dados cadastrais fictícios",20,"cadastro");
        Assert.Equal("dados cadastrais fictícios",service.Decifrar(cipher,20,"cadastro"));
        Assert.ThrowsAny<CryptographicException>(()=>service.Decifrar(cipher,20));
        Assert.ThrowsAny<CryptographicException>(()=>service.Decifrar(cipher,21,"cadastro"));
        Assert.ThrowsAny<CryptographicException>(()=>Criar("producao").Decifrar(cipher,20,"cadastro"));
        var credencial=service.Cifrar("credencial anterior",20);
        Assert.Equal("credencial anterior",service.Decifrar(credencial,20));
        Assert.ThrowsAny<CryptographicException>(()=>service.Decifrar(credencial,20,"cadastro"));
    }

    [Fact]
    public void TokenWebhookNaoValeParaOutroRecebedorOuAmbiente()
    {
        var service=Criar();
        var token=service.TokenWebhook(20);
        Assert.True(service.ValidarToken(20,token));
        Assert.False(service.ValidarToken(21,token));
        Assert.False(service.ValidarToken(20,""));
        Assert.False(Criar("producao").ValidarToken(20,token));
    }

    [Theory]
    [InlineData("https://sandbox.asaas.com/onboarding/abc",true)]
    [InlineData("https://asaas.com/onboarding/abc",true)]
    [InlineData("https://asaas.com.exemplo.org/a",false)]
    [InlineData("http://asaas.com/a",false)]
    public void AceitaApenasLinksHttpsAsaas(string url,bool valido)=>Assert.Equal(valido,AsaasAgendamentos.UrlSegura(url));

    [Fact]
    public void CalculaTotalDoCheckoutEmCentavos()
    {
        using var json=JsonDocument.Parse("""{"items":[{"value":50.00,"quantity":1},{"value":2.05,"quantity":1}]}""");
        Assert.Equal(5205L,AsaasAgendamentos.TotalCheckout(json.RootElement));
        using var invalido=JsonDocument.Parse("""{"items":[{"value":50,"quantity":0}]}""");
        Assert.Null(AsaasAgendamentos.TotalCheckout(invalido.RootElement));
    }
}
