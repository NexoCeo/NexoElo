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

    [HttpGet("historico")]
    public async Task<IActionResult> History([FromQuery]int pagina=1)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(pagina<1||pagina>10000)return BadRequest();
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));await db.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand(@"SELECT f.id,f.evento,f.estado,f.tokens,f.criado_em,f.atualizado_em,u.nome_usuario,f.agendamento_id,f.motivo FROM whatsapp_fila f JOIN usuarios u ON u.id_usuario=f.cliente_usuario_id WHERE f.usuario_id=@id ORDER BY f.id DESC LIMIT 51 OFFSET @offset",db);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("offset",(pagina-1)*50);
        var items=new List<object>();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))items.Add(new {id=rd.GetInt64(0),evento=rd.GetString(1),estado=rd.GetString(2),tokens=rd.GetInt32(3),criadoEm=rd.GetDateTime(4),atualizadoEm=rd.GetDateTime(5),cliente=rd.GetString(6),agendamentoId=rd.IsDBNull(7)?(int?)null:rd.GetInt32(7),motivo=rd.IsDBNull(8)?null:rd.GetString(8)});
        return Ok(new {itens=items.Take(50),pagina,temMais=items.Count>50});
    }

    public sealed record RecoveryPeriod(int Meses);
    [HttpGet("periodo-recuperacao")]
    public async Task<IActionResult> GetRecoveryPeriod()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));await db.OpenAsync();
        await using var cmd=new NpgsqlCommand("SELECT meses_recuperacao FROM whatsapp_conexoes WHERE usuario_id=@id",db);
        cmd.Parameters.AddWithValue("id",id);
        var result=await cmd.ExecuteScalarAsync();
        return result is int meses?Ok(new {meses}):NotFound();
    }
    [HttpPut("periodo-recuperacao")]
    public async Task<IActionResult> SetRecoveryPeriod(RecoveryPeriod input)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(input.Meses is not (3 or 6 or 12 or 24))return BadRequest();
        var plano=await _planos.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));await db.OpenAsync();
        await using var tx=await db.BeginTransactionAsync();
        await using var cmd=new NpgsqlCommand("UPDATE whatsapp_conexoes SET meses_recuperacao=@meses WHERE usuario_id=@id",db,tx);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("meses",input.Meses);
        if(await cmd.ExecuteNonQueryAsync()!=1)return NotFound();
        await tx.CommitAsync();
        return NoContent();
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
