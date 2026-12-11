using Microsoft.Extensions.Configuration;
using Moq;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Domain.Models;
using SaaS.Infrastructure.Services;
using Stripe;
using Xunit;

namespace SaaS.Api.Tests;

public class StripeAssinaturaRecuperacaoTests
{
    private static Subscription Criar(DateTime agora) => new()
    {
        Id = "sub_correta",
        CustomerId = "cus_correto",
        Status = "active",
        CollectionMethod = "charge_automatically",
        LatestInvoice = new Invoice { Id = "in_correta", Status = "paid" },
        Metadata = new Dictionary<string, string> { ["usuario_id"] = "20" },
        Items = new StripeList<SubscriptionItem>
        {
            Data = new List<SubscriptionItem>
            {
                new() { Price = new Price { Id = "price_correto" }, CurrentPeriodEnd = agora.AddDays(30) }
            }
        }
    };

    private static string? Configurar(string chave) =>
        chave == "Stripe:Prices:INTERMEDIARIO" ? "price_correto" : null;

    [Theory]
    [InlineData("ok", true)]
    [InlineData("outro_cliente", false)]
    [InlineData("outro_usuario", false)]
    [InlineData("sem_pagamento", false)]
    [InlineData("incompleta", false)]
    [InlineData("preco_desconhecido", false)]
    [InlineData("expirada", false)]
    [InlineData("outra_assinatura", false)]
    public void RecuperaSomenteAssinaturaPagaDoProprioUsuario(string caso, bool esperado)
    {
        var agora = DateTime.UtcNow;
        var assinatura = Criar(agora);
        var usuario = new UsuarioAssinaturaInfoModel { UsuarioId = 20, StripeCustomerId = "cus_correto" };
        switch (caso)
        {
            case "outro_cliente": assinatura.CustomerId = "cus_outro"; break;
            case "outro_usuario": assinatura.Metadata["usuario_id"] = "21"; break;
            case "sem_pagamento": assinatura.LatestInvoice.Status = "open"; break;
            case "incompleta": assinatura.Status = "incomplete"; break;
            case "preco_desconhecido": assinatura.Items.Data[0].Price.Id = "price_outro"; break;
            case "expirada": assinatura.Items.Data[0].CurrentPeriodEnd = agora.AddDays(-1); break;
            case "outra_assinatura":
                usuario.StripeSubscriptionId = "sub_outra";
                usuario.Status = SaaS.Domain.Enums.StatusAssinatura.ATIVA;
                break;
        }
        Assert.Equal(esperado, StripeAssinaturaRecuperacao.PodeRecuperar(assinatura, usuario, Configurar, agora));
    }

    [Fact]
    public async Task SemClienteStripeNaoConsultaApiNemAlteraBanco()
    {
        var repo = new Mock<IAssinaturaRepository>(MockBehavior.Strict);
        repo.Setup(x => x.ObterAssinaturaUsuario(20)).ReturnsAsync(new UsuarioAssinaturaInfoModel { UsuarioId = 20 });
        var service = new StripePaymentService(repo.Object, new ConfigurationBuilder().Build());
        Assert.False(await service.RecuperarAssinaturaUsuarioAsync(20));
        repo.Verify(x => x.ObterAssinaturaUsuario(20), Times.Once);
        repo.VerifyNoOtherCalls();
    }
    [Theory]
    [InlineData("https://example.com/assinatura", "https://example.com/assinatura?assinatura=sucesso")]
    [InlineData("https://example.com/planos?plano=PREMIUM&assinatura=cancelada", "https://example.com/planos?plano=PREMIUM&assinatura=sucesso")]
    public void RetornoCheckoutSempreSinalizaConfirmacao(string entrada, string esperado)
    {
        Assert.Equal(esperado, StripePaymentService.PrepararUrlSucesso(entrada));
    }
}
