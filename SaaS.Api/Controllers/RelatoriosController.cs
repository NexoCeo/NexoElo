using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Application.Interfaces.Services;
using SaaS.Domain.Enums;

namespace SaaS.Api.Controllers;

[Route("api/[controller]")]
[ApiController]
[Authorize(Roles = $"{nameof(TipoUsuario.EMPRESA)},{nameof(TipoUsuario.AUTONOMO)}")]
public sealed class RelatoriosController : ControllerBase
{
    private readonly IRelatorioService _relatorioService;
    private readonly PlanoAcessoService _planos;
    private readonly ILogger<RelatoriosController> _logger;

    public RelatoriosController(IRelatorioService relatorioService, PlanoAcessoService planos, ILogger<RelatoriosController> logger)
    {
        _relatorioService = relatorioService;
        _planos = planos;
        _logger = logger;
    }

    [HttpGet("periodos-disponiveis")]
    public async Task<IActionResult> ObterPeriodosDisponiveis()
    {
        if (!User.TryGetUsuarioId(out var usuarioId)) return Unauthorized();
        var acesso = await _planos.ConsultarAsync(usuarioId);
        if (!acesso.AcessoAtivo || !acesso.RelatoriosLiberados ||
            acesso.Plano is not ("INTERMEDIARIO" or "PREMIUM" or "GRATIS")) return Forbid();
        Response.Headers.CacheControl = "no-store";
        return Ok(await _relatorioService.ObterDiasComMovimentoAsync(usuarioId));
    }

    [HttpGet("{tipo}")]
    public async Task<IActionResult> GerarRelatorio(
        string tipo,
        [FromQuery] int ano,
        [FromQuery] int mes,
        [FromQuery] string idioma = "pt",
        [FromQuery] DateTime? inicio = null,
        [FromQuery] DateTime? fim = null)
    {
        if (!User.TryGetUsuarioId(out var usuarioId))
            return Unauthorized();

        if (!TipoRelatorioExtensions.TryFromRoute(tipo, out var tipoRelatorio))
        {
            return BadRequest(new
            {
                erro = "Relatório inválido."
            });
        }

        var acesso = await _planos.ConsultarAsync(usuarioId);
        if (!acesso.AcessoAtivo || !acesso.RelatoriosLiberados || !tipoRelatorio.PermitidoNoPlano(acesso.Plano))
            return StatusCode(403, new { erro = "Relatório indisponível no seu plano." });

        if (inicio.HasValue != fim.HasValue || (inicio.HasValue && (fim!.Value.Date < inicio.Value.Date || (fim.Value.Date-inicio.Value.Date).TotalDays>731 || inicio.Value.Year<2000 || fim.Value.Year>2100)))
            return BadRequest(new { erro = "Informe um período válido de até 24 meses." });
        if (!inicio.HasValue && (ano is < 2000 or > 2100 || mes is < 1 or > 12))
            return BadRequest(new { erro = "Informe um mês e um ano válidos." });

        try
        {
            // CultureInfo.CurrentUICulture flows with async operations for this request.
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(
                string.Equals(idioma, "en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "pt-BR");
            var arquivo = inicio.HasValue && fim.HasValue
                ? await _relatorioService.GerarRelatorioPeriodoAsync(usuarioId,tipoRelatorio,inicio.Value,fim.Value)
                : await _relatorioService.GerarRelatorioAsync(
                usuarioId,
                tipoRelatorio,
                ano,
                mes);

            Response.Headers.CacheControl = "no-store";
            return File(arquivo.Conteudo, "application/pdf", arquivo.NomeArquivo);
        }
        catch (UnauthorizedAccessException)
        {
            return Forbid();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { erro = ex.Message });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao gerar relatório. UsuarioId={UsuarioId}; Tipo={Tipo}; Ano={Ano}; Mes={Mes}; Inicio={Inicio}; Fim={Fim}; TraceId={TraceId}",
                usuarioId, tipoRelatorio, ano, mes, inicio, fim, HttpContext.TraceIdentifier);
            return StatusCode(500, new { erro = "Não foi possível gerar o relatório.", codigo = "RELATORIO_GERACAO", referencia = HttpContext.TraceIdentifier });
        }
    }
}
