using Microsoft.Extensions.Configuration;
using Moq;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Domain.Models;
using SaaS.Domain.Rules;
using SaaS.Infrastructure.Services;
using SaaS.Domain.Exceptions;
using Xunit;

namespace SaaS.Api.Tests;

public class StripePriceConfigurationTests
{
    [Theory]
    [InlineData("BASICO", "ESSENCIAL", 5990)]
    [InlineData("INTERMEDIARIO", "INTERMEDIARIO", 14990)]
    [InlineData("AVANCADO", "PREMIUM", 24990)]
    public async Task PrecoAusenteIdentificaChaveAtualSemChamarStripe(string entrada, string plano, long centavos)
    {
        var repo = new Mock<IAssinaturaRepository>(MockBehavior.Strict);
        var service = new StripePaymentService(repo.Object, new ConfigurationBuilder().Build());
        var erro = await Assert.ThrowsAsync<CheckoutConfiguracaoException>(() =>
            service.CriarCheckoutAssinatura(new CriarCheckoutAssinaturaModel { UsuarioId = 1, Plano = entrada }));
        Assert.Contains($"Stripe__Prices__{plano}", erro.Message);
        Assert.Equal(centavos, PlanoAssinaturaCatalogo.PrecoMensalCentavos(plano));
        repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task IdProdutoNaoPodeSerUsadoComoPreco()
    {
        var repo = new Mock<IAssinaturaRepository>(MockBehavior.Strict);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:Prices:ESSENCIAL"] = "prod_incorreto"
        }).Build();
        var service = new StripePaymentService(repo.Object, config);
        var erro = await Assert.ThrowsAsync<CheckoutConfiguracaoException>(() =>
            service.CriarCheckoutAssinatura(new CriarCheckoutAssinaturaModel { UsuarioId = 1, Plano = "ESSENCIAL" }));
        Assert.Contains("Stripe__Prices__ESSENCIAL", erro.Message);
        Assert.Contains("price_", erro.Message);
        repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task IdRepetidoEmPlanosDiferentesNaoCriaCheckout()
    {
        var repo = new Mock<IAssinaturaRepository>(MockBehavior.Strict);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:Prices:ESSENCIAL"] = "price_duplicado",
            ["Stripe:Prices:PREMIUM"] = "price_duplicado"
        }).Build();
        var service = new StripePaymentService(repo.Object, config);
        var erro = await Assert.ThrowsAsync<CheckoutConfiguracaoException>(() =>
            service.CriarCheckoutAssinatura(new CriarCheckoutAssinaturaModel { UsuarioId = 1, Plano = "ESSENCIAL" }));
        Assert.Contains("ambigua", erro.Message);
        repo.VerifyNoOtherCalls();
    }
    [Fact]
    public void PrecoConfiguradoComEspacosContinuaReconhecido()
    {
        Assert.Equal("INTERMEDIARIO", PlanoAssinaturaCatalogo.ResolverPreco("price_teste",
            chave => chave == "Stripe:Prices:INTERMEDIARIO" ? " price_teste  " : null));
    }

    [Fact]
    public async Task CheckoutReservadoSemSessaoRetornaConflitoSemCriarPagamento()
    {
        var repo = new Mock<IAssinaturaRepository>(MockBehavior.Strict);
        repo.Setup(r => r.ObterAssinaturaUsuario(1)).ReturnsAsync(new UsuarioAssinaturaInfoModel { UsuarioId = 1 });
        repo.Setup(r => r.ReservarCheckoutAsync(1)).ReturnsAsync(false);
        repo.Setup(r => r.ObterSessaoCheckoutAtivaAsync(1)).ReturnsAsync((string?)null);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:Prices:INTERMEDIARIO"] = "price_teste",
            ["Stripe:SecretKey"] = "sk_test_example",
            ["Stripe:SuccessUrl"] = "https://example.com/success",
            ["Stripe:CancelUrl"] = "https://example.com/cancel"
        }).Build();
        var service = new StripePaymentService(repo.Object, config);
        var erro = await Assert.ThrowsAsync<CheckoutConflitoException>(() =>
            service.CriarCheckoutAssinatura(new CriarCheckoutAssinaturaModel { UsuarioId = 1, Plano = "INTERMEDIARIO" }));
        Assert.Equal("CHECKOUT_EM_ANDAMENTO", erro.Codigo);
        repo.Verify(r => r.LiberarCheckoutAsync(1), Times.Never);
    }
}
