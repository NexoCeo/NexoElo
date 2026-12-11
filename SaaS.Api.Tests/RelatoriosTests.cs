using System.Reflection;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SaaS.Api.Controllers;
using SaaS.Api.Services;
using Microsoft.Extensions.Configuration;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Application.Interfaces.Services;
using SaaS.Domain.Enums;
using SaaS.Domain.Models;
using SaaS.Infrastructure.Services;
using Xunit;

namespace SaaS.Api.Tests;

public sealed class RelatoriosTests
{
    [Theory]
    [InlineData("JOÃO VITOR", "João Vitor")]
    [InlineData(" CLIENTE   TESTE 1 ", "Cliente Teste 1")]
    [InlineData("MARIA DA SILVA", "Maria da Silva")]
    [InlineData("NexoCeo", "NexoCeo")]
    [InlineData("iFood", "iFood")]
    public void NormalizacaoDeNomesMantemGrafiaEAcentos(string entrada, string esperado)
    {
        var metodo = typeof(RelatorioService).GetMethod("NormalizarNome", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(esperado, metodo.Invoke(null, [entrada]));
    }

    [Theory]
    [InlineData("CONCLUIDO", "NAO_INFORMADO", "PAGO", null, 50)]
    [InlineData("CONCLUIDO", "PENDENTE", "PAGO", 45, 50)]
    [InlineData("CONCLUIDO", "REEMBOLSADO", "PAGO", 45, 50)]
    [InlineData("CONCLUIDO", "PAGO", "PAGO", 55, 55)]
    [InlineData("CANCELADO", "NAO_INFORMADO", "SEM_REGISTRO", null, null)]
    [InlineData("AGENDADO", "PENDENTE", "PENDENTE", 50, 50)]
    [InlineData("AGENDADO", "PAGO", "PAGO", 50, 50)]
    public void RelatorioConsideraConcluidosPagosSemAlterarRegistroFinanceiro(string status, string pagamento, string esperado, int? registrado, int? valorEsperado)
    {
        var item = new RelatorioAgendamentoItemModel { Status = status, PagamentoStatus = pagamento, PagamentoValor = registrado, Valor = 50 };
        var flags = BindingFlags.Static | BindingFlags.NonPublic;
        Assert.Equal(esperado, typeof(RelatorioService).GetMethod("SituacaoPagamento", flags)!.Invoke(null, [item]));
        var valor = (decimal?)typeof(RelatorioService).GetMethod("ValorConsideradoPagamento", flags)!.Invoke(null, [item]);
        Assert.Equal((decimal?)valorEsperado, valor);
        Assert.Equal(pagamento, item.PagamentoStatus);
    }

    [Fact]
    public void ControllerPermiteSomenteEmpresaEAutonomo()
    {
        var authorize = typeof(RelatoriosController)
            .GetCustomAttribute<AuthorizeAttribute>();

        Assert.NotNull(authorize);
        Assert.Equal("EMPRESA,AUTONOMO", authorize!.Roles);
    }

    [Fact]
    public async Task ControllerUsaUsuarioDoTokenERetornaPdf()
    {
        var service = new Mock<IRelatorioService>();
        service
            .Setup(item => item.GerarRelatorioAsync(
                7,
                TipoRelatorio.FINANCEIRO,
                2026,
                8))
            .ReturnsAsync(new RelatorioArquivoModel
            {
                NomeArquivo = "financeiro-2026-08.pdf",
                Conteudo = Encoding.ASCII.GetBytes("%PDF-test")
            });

        var controller = new RelatoriosController(service.Object, CriarAcesso("PREMIUM"), Microsoft.Extensions.Logging.Abstractions.NullLogger<RelatoriosController>.Instance)
        {
            ControllerContext = CriarContexto(7)
        };

        var result = await controller.GerarRelatorio(
            "financeiro",
            2026,
            8);

        var arquivo = Assert.IsType<FileContentResult>(result);
        Assert.Equal("application/pdf", arquivo.ContentType);
        Assert.Equal("financeiro-2026-08.pdf", arquivo.FileDownloadName);
        service.VerifyAll();
    }

    [Fact]
    public async Task ControllerRejeitaTipoEPeriodoInvalidos()
    {
        var controller = new RelatoriosController(Mock.Of<IRelatorioService>(), CriarAcesso("PREMIUM"), Microsoft.Extensions.Logging.Abstractions.NullLogger<RelatoriosController>.Instance)
        {
            ControllerContext = CriarContexto(7)
        };

        Assert.IsType<BadRequestObjectResult>(
            await controller.GerarRelatorio("inexistente", 2026, 8));
        Assert.IsType<BadRequestObjectResult>(
            await controller.GerarRelatorio("agenda-e-ocupacao", 2026, 13));
    }

    [Theory]
    [InlineData(TipoRelatorio.FINANCEIRO)]
    [InlineData(TipoRelatorio.SERVICOS)]
    [InlineData(TipoRelatorio.AGENDA_E_OCUPACAO)]
    [InlineData(TipoRelatorio.CLIENTES)]
    [InlineData(TipoRelatorio.DESEMPENHO_GERAL)]
    [InlineData(TipoRelatorio.NEXO_INSIGHTS)]
    public async Task ServiceGeraPdfValidoParaCadaRelatorio(TipoRelatorio tipo)
    {
        var repository = new Mock<IRelatorioRepository>();
        repository
            .Setup(item => item.ObterRelatorioMensalAsync(7, 2026, 8))
            .ReturnsAsync(CriarDados());

        var service = new RelatorioService(repository.Object);

        var arquivo = await service.GerarRelatorioAsync(7, tipo, 2026, 8);

        Assert.EndsWith("-2026-08.pdf", arquivo.NomeArquivo);
        Assert.True(arquivo.Conteudo.Length > 500);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(arquivo.Conteudo, 0, 4));
    }

    [Theory]
    [InlineData(TipoRelatorio.FINANCEIRO)]
    [InlineData(TipoRelatorio.SERVICOS)]
    [InlineData(TipoRelatorio.AGENDA_E_OCUPACAO)]
    [InlineData(TipoRelatorio.CLIENTES)]
    [InlineData(TipoRelatorio.DESEMPENHO_GERAL)]
    [InlineData(TipoRelatorio.NEXO_INSIGHTS)]
    public async Task ServiceGeraPdfValidoSemMovimentacao(TipoRelatorio tipo)
    {
        var repository = new Mock<IRelatorioRepository>();
        repository.Setup(x => x.ObterRelatorioMensalAsync(7, 2026, 8))
            .ReturnsAsync(new RelatorioMensalModel
            {
                ResponsavelNome = "Autônomo Teste",
                ResponsavelTipo = "AUTONOMO",
                PeriodoInicio = new DateTime(2026, 8, 1),
                PeriodoFim = new DateTime(2026, 8, 31)
            });
        var arquivo = await new RelatorioService(repository.Object).GerarRelatorioAsync(7, tipo, 2026, 8);
        Assert.True(arquivo.Conteudo.Length > 500);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(arquivo.Conteudo, 0, 4));
    }

    [Fact]
    public async Task FalhaDeGeracaoRetornaReferenciaSemDetalhesInternos()
    {
        var service = new Mock<IRelatorioService>();
        service.Setup(x => x.GerarRelatorioAsync(7, TipoRelatorio.FINANCEIRO, 2026, 8))
            .ThrowsAsync(new InvalidOperationException("detalhe interno"));
        var controller = new RelatoriosController(service.Object, CriarAcesso("PREMIUM"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RelatoriosController>.Instance)
        { ControllerContext = CriarContexto(7) };
        controller.HttpContext.TraceIdentifier = "relatorio-teste";
        var result = Assert.IsType<ObjectResult>(await controller.GerarRelatorio("financeiro", 2026, 8));
        Assert.Equal(500, result.StatusCode);
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.Contains("relatorio-teste", json);
        Assert.Contains("RELATORIO_GERACAO", json);
        Assert.DoesNotContain("detalhe interno", json);
    }

    [Theory]
    [InlineData(TipoRelatorio.FINANCEIRO,
        "Financeiro",
        "Resumo, perdas, projeção de faturamento e situação dos pagamentos.")]
    [InlineData(TipoRelatorio.SERVICOS,
        "Serviços",
        "Serviços mais realizados e faturamento por serviço.")]
    [InlineData(TipoRelatorio.AGENDA_E_OCUPACAO,
        "Agenda e ocupação",
        "Agenda e horários de maior demanda.")]
    public void TitulosEDescricoesPossuemAcentuacaoEmPortugues(
        TipoRelatorio tipo, string tituloEsperado, string descricaoEsperada)
    {
        var culturaAnterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("pt-BR");

            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var obterTitulo = typeof(RelatorioService).GetMethod("ObterTitulo", flags)!;
            var obterDescricao = typeof(RelatorioService).GetMethod("ObterDescricao", flags)!;

            Assert.Equal(tituloEsperado, obterTitulo.Invoke(null, [tipo]));
            Assert.Equal(descricaoEsperada, obterDescricao.Invoke(null, [tipo]));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culturaAnterior;
        }
    }

    [Theory]
    [InlineData("Concluídos", "Completed")]
    [InlineData("Ticket médio", "Average ticket")]
    [InlineData("Execuções", "Completed appointments")]
    [InlineData("Serviços ativos", "Active services")]
    [InlineData("Ranking de serviços concluídos", "Ranking of completed services")]
    [InlineData("Serviço", "Service")]
    [InlineData("Participação", "Share")]
    [InlineData("Agendamentos do período", "Appointments during this period")]
    [InlineData("Concluído", "Completed")]
    public void RotulosAcentuadosMantemTraducoesEmIngles(string portugues, string ingles)
    {
        var culturaAnterior = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            var localizador = typeof(RelatorioService).GetMethod(
                "L", BindingFlags.Static | BindingFlags.NonPublic)!;

            System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("pt-BR");
            Assert.Equal(portugues, localizador.Invoke(null, [portugues]));

            System.Globalization.CultureInfo.CurrentUICulture =
                System.Globalization.CultureInfo.GetCultureInfo("en-US");
            Assert.Equal(ingles, localizador.Invoke(null, [portugues]));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = culturaAnterior;
        }
    }

    [Theory]
    [InlineData("ESSENCIAL", "financeiro", false)]
    [InlineData("INTERMEDIARIO", "financeiro", true)]
    [InlineData("INTERMEDIARIO", "servicos", true)]
    [InlineData("INTERMEDIARIO", "agenda-e-ocupacao", false)]
    [InlineData("INTERMEDIARIO", "clientes", false)]
    [InlineData("INTERMEDIARIO", "desempenho-geral", false)]
    [InlineData("INTERMEDIARIO", "nexo-insights", false)]
    [InlineData("PREMIUM", "nexo-insights", true)]
    [InlineData("GRATIS", "financeiro", true)]
    [InlineData("GRATIS", "servicos", true)]
    [InlineData("GRATIS", "agenda-e-ocupacao", true)]
    [InlineData("GRATIS", "clientes", true)]
    [InlineData("GRATIS", "desempenho-geral", true)]
    [InlineData("GRATIS", "nexo-insights", true)]
    public async Task ControllerRespeitaPermissoesPorPlano(string plano, string rota, bool permitido)
    {
        var service = new Mock<IRelatorioService>();
        service.Setup(x => x.GerarRelatorioAsync(7, It.IsAny<TipoRelatorio>(), 2026, 8))
            .ReturnsAsync(new RelatorioArquivoModel { NomeArquivo = "teste.pdf", Conteudo = [1,2,3] });
        var controller = new RelatoriosController(service.Object, CriarAcesso(plano), Microsoft.Extensions.Logging.Abstractions.NullLogger<RelatoriosController>.Instance) { ControllerContext = CriarContexto(7) };
        var result = await controller.GerarRelatorio(rota, 2026, 8);
        if (permitido) Assert.IsType<FileContentResult>(result);
        else Assert.Equal(403, Assert.IsType<ObjectResult>(result).StatusCode);
        service.Verify(x => x.GerarRelatorioAsync(7, It.IsAny<TipoRelatorio>(), 2026, 8), permitido ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("resumo-financeiro")]
    [InlineData("agenda-mensal")]
    [InlineData("ranking-clientes")]
    [InlineData("0")]
    public void RotasAntigasNaoExistem(string rota) => Assert.False(TipoRelatorioExtensions.TryFromRoute(rota, out _));

    private static PlanoAcessoService CriarAcesso(string plano)
    {
        var repository = new Mock<IAssinaturaRepository>();
        repository.Setup(x => x.ObterAssinaturaUsuario(7)).ReturnsAsync(new UsuarioAssinaturaInfoModel
        {
            UsuarioId = 7, Status = plano == "GRATIS" ? StatusAssinatura.TRIAL : StatusAssinatura.ATIVA,
            StripeSubscriptionId = plano == "GRATIS" ? null : "sub_test",
            StripePriceId = plano == "GRATIS" ? null : "price_test",
            DataCriacaoUsuario = DateTime.UtcNow.AddDays(-1), DataFimAssinatura = DateTime.UtcNow.AddDays(30)
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [$"Stripe:Prices:{plano}"] = "price_test" }).Build();
        return new PlanoAcessoService(repository.Object, config);
    }

    private static ControllerContext CriarContexto(int usuarioId)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, usuarioId.ToString())],
            "Test");

        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(identity)
            }
        };
    }

    private static RelatorioMensalModel CriarDados()
    {
        return new RelatorioMensalModel
        {
            ResponsavelNome = "Empresa Teste",
            ResponsavelTipo = "EMPRESA",
            PeriodoInicio = new DateTime(2026, 8, 1),
            PeriodoFim = new DateTime(2026, 8, 31),
            TotalAgendamentos = 4,
            TotalAgendados = 1,
            TotalConcluidos = 2,
            TotalCancelados = 1,
            FaturamentoTotal = 250,
            TicketMedio = 125,
            Servicos =
            [
                new RelatorioServicoModel
                {
                    Nome = "Corte",
                    QuantidadeConcluida = 2,
                    Faturamento = 250
                }
            ],
            FaturamentoPorDia =
            [
                new RelatorioFaturamentoDiaModel
                {
                    Data = new DateTime(2026, 8, 10),
                    QuantidadeConcluida = 2,
                    Faturamento = 250
                }
            ],
            Agendamentos =
            [
                new RelatorioAgendamentoItemModel
                {
                    DataAgendamento = new DateTime(2026, 8, 10, 9, 0, 0),
                    ClienteNome = "Cliente Teste",
                    PrestadorNome = "Profissional Teste",
                    ServicoNome = "Corte",
                    Status = "CONCLUIDO",
                    Valor = 125
                }
            ]
        };
    }
}
