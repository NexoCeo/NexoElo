using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Domain.Rules;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/WhatsappBusiness/fila")]
[Authorize(Roles="EMPRESA,AUTONOMO")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class WhatsAppQueueController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly PlanoAcessoService _planos;
    public WhatsAppQueueController(IConfiguration config,PlanoAcessoService planos)
    { _config=config; _planos=planos; }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand(@"SELECT evento,estado,count(*)::bigint
 FROM whatsapp_fila WHERE usuario_id=@id GROUP BY evento,estado ORDER BY evento,estado",db);
        cmd.Parameters.AddWithValue("id",id);
        var rows=new List<object>();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))rows.Add(new {evento=rd.GetString(0),estado=rd.GetString(1),quantidade=rd.GetInt64(2)});
        return Ok(new {itens=rows,enviosDisponiveis=false});
    }

    // Preparação explícita de lembretes; não reserva créditos e não chama a Meta.
    [HttpPost("preparar-lembretes")]
    public async Task<IActionResult> Prepare()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        var ct=HttpContext.RequestAborted;
        var count=await new WhatsAppReminderPreparation(_config).PrepareAsync(id,ct);
        return Ok(new {preparados=count,enviosDisponiveis=false,tokensDescontados=0});
    }

    // Reutiliza a classificação das métricas; prepara somente destinatários consentidos.
    [HttpPost("preparar-recuperacao")]
    public async Task<IActionResult> PrepareRecovery([FromQuery] DateTimeOffset inicioPeriodo,[FromQuery] DateTimeOffset fimPeriodo)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(inicioPeriodo==default || fimPeriodo<=inicioPeriodo || (fimPeriodo-inicioPeriodo).TotalDays>733)
            return BadRequest(new {erro="Período inválido."});
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        var ct=HttpContext.RequestAborted;
        var count=await new WhatsAppRecoveryPreparation(_config).PrepareAsync(id,inicioPeriodo,fimPeriodo,ct);
        return Ok(new {preparados=count,enviosDisponiveis=false,tokensDescontados=0});
    }
}
