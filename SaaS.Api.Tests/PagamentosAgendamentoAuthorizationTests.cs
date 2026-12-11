using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using SaaS.Api.Controllers;
using System.Reflection;
using Xunit;

namespace SaaS.Api.Tests;

public class PagamentosAgendamentoAuthorizationTests
{
    [Theory]
    [InlineData(nameof(PagamentosAgendamentoController.MinhaConfiguracao))]
    [InlineData(nameof(PagamentosAgendamentoController.SincronizarMinhaConfiguracao))]
    [InlineData(nameof(PagamentosAgendamentoController.SalvarConfiguracao))]
    [InlineData(nameof(PagamentosAgendamentoController.DadosCadastrais))]
    [InlineData(nameof(PagamentosAgendamentoController.SalvarDadosCadastrais))]
    [InlineData(nameof(PagamentosAgendamentoController.ConectarAsaas))]
    [InlineData(nameof(PagamentosAgendamentoController.DocumentosAsaas))]
    [InlineData(nameof(PagamentosAgendamentoController.EnviarDocumentoAsaas))]
    [InlineData(nameof(PagamentosAgendamentoController.ListarPendentes))]
    [InlineData(nameof(PagamentosAgendamentoController.ConfirmarPresencial))]
    public void GerenciamentoExigeEmpresaOuAutonomo(string action)
    {
        var method=typeof(PagamentosAgendamentoController).GetMethod(action)!;
        Assert.NotNull(method);
        Assert.NotNull(method.GetCustomAttributes<HttpMethodAttribute>().FirstOrDefault());
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal(typeof(SaaS.Api.Services.PagamentosPlanoFilter), method.GetCustomAttribute<Microsoft.AspNetCore.Mvc.TypeFilterAttribute>()?.ImplementationType);
        var auth=Assert.Single(method.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(new[]{"AUTONOMO","EMPRESA"},auth.Roles!.Split(',').Select(x=>x.Trim()).OrderBy(x=>x).ToArray());
    }

    [Theory]
    [InlineData(nameof(PagamentosAgendamentoController.Checkout))]
    [InlineData(nameof(PagamentosAgendamentoController.RegistrarPresencial))]
    public void PagamentoContinuaDisponivelAoCliente(string action)
    {
        var method=typeof(PagamentosAgendamentoController).GetMethod(action)!;
        Assert.Equal("CLIENTE",Assert.Single(method.GetCustomAttributes<AuthorizeAttribute>()).Roles);
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
