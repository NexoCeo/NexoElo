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
    public void ErroAsaasNaoRevelaDadosPessoaisNemToken()
    {
        var falha=AsaasFalha.Interpretar(400,"""{"errors":[{"code":"invalid_object","description":"O email titular@example.com já está em uso."}]}""");
        Assert.Equal("invalid_object",falha.Codigo);
        Assert.Contains("já está cadastrado",falha.Detalhe);
        Assert.DoesNotContain("titular@example.com",falha.Detalhe);
        Assert.DoesNotContain("titular@example.com",falha.Message);
        var outra=AsaasFalha.Interpretar(401,"""{"errors":[{"code":"segredo123","description":"token secreto"}]}""");
        Assert.Equal("erro_http",outra.Codigo);
        Assert.DoesNotContain("segredo",outra.Message);
        Assert.Contains("chave API",outra.Detalhe);
    }

    [Fact]
    public async Task SimulacaoNaoPodeSerExecutadaEmProducao()
    {
        Assert.False(Criar("producao").SimulacaoSandbox);
        Assert.True(Criar().SimulacaoSandbox);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>Criar("producao").Chamar(HttpMethod.Post,"sandbox/myAccount/approve","ficticia"));
    }

    [Theory]
    [InlineData("APPROVED",true)]
    [InlineData("PENDING",false)]
    [InlineData("AWAITING_APPROVAL",false)]
    [InlineData("REJECTED",false)]
    [InlineData("invalido",false)]
    public void SomenteStatusGeralAprovadoLiberaConta(string general,bool aprovada)
    {
        using var doc=JsonDocument.Parse(JsonSerializer.Serialize(new {general,commercialInfo="APPROVED",documentation="PENDING"}));
        var situacao=SituacaoAsaas.Ler(doc.RootElement);
        Assert.Equal(aprovada,situacao.Aprovada);
        Assert.Equal("PENDING",situacao.Documentation);
    }

    [Theory]
    [InlineData(5000,0,199,5199)]
    [InlineData(5000,299,49,5205)]
    [InlineData(10000,299,49,10359)]
    public void RepassaTarifaSobreValorBruto(long valor,int bps,long fixa,long total)
    {
        var calculado=AsaasAgendamentos.CalcularTotal(valor,bps,fixa);
        Assert.Equal(total,calculado.Total);
        Assert.Equal(total-valor,calculado.Tarifa);
        Assert.True(total-fixa-total*bps/10000m>=valor);
    }

    [Fact]
    public void LeTarifasReaisDaSubcontaComPromocaoELimites()
    {
        using var json=JsonDocument.Parse("""{"payment":{"creditCard":{"operationValue":0.49,"oneInstallmentPercentage":2.99,"discountOneInstallmentPercentage":1.99,"discountExpiration":"2027-12-01T00:00:00Z"},"pix":{"percentageFee":0.99,"minimumFeeValue":0.29,"maximumFeeValue":1.99,"monthlyCreditsWithoutFee":0,"creditsReceivedOfCurrentMonth":0}}}""");
        var taxa=AsaasTarifas.Ler(json.RootElement,new DateTimeOffset(2026,12,11,0,0,0,TimeSpan.Zero));
        Assert.Equal(199,taxa.CartaoBps);
        Assert.Equal(99,taxa.PixBps);
        Assert.Equal(1029,taxa.Calcular(1000,"PIX").Total);
        Assert.Equal(50199,taxa.Calcular(50000,"PIX").Total);
    }
    [Fact]
    public void FranquiaPixDisponivelNaoGeraTarifa()
    {
        using var json=JsonDocument.Parse("""{"payment":{"creditCard":{"operationValue":0.49,"oneInstallmentPercentage":2.99},"pix":{"fixedFeeValue":1.99,"monthlyCreditsWithoutFee":30,"creditsReceivedOfCurrentMonth":10}}}""");
        Assert.Equal(5000,AsaasTarifas.Ler(json.RootElement,DateTimeOffset.UtcNow).Calcular(5000,"PIX").Total);
    }

    [Fact]
    public void CalculaTotalDoCheckoutEmCentavos()
    {
        using var json=JsonDocument.Parse("""{"items":[{"value":50.00,"quantity":1},{"value":2.05,"quantity":1}]}""");
        Assert.Equal(5205L,AsaasAgendamentos.TotalCheckout(json.RootElement));
        using var invalido=JsonDocument.Parse("""{"items":[{"value":50,"quantity":0}]}""");
        Assert.Null(AsaasAgendamentos.TotalCheckout(invalido.RootElement));
    }
}
