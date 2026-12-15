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
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        var agora=DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"America/Sao_Paulo").DateTime,DateTimeKind.Unspecified);
        await using var cmd=new NpgsqlCommand(@"
 INSERT INTO whatsapp_fila(usuario_id,cliente_usuario_id,agendamento_id,evento,identificador,tokens)
 SELECT @id,c.usuario_fk,a.id_agendamento,'LEMBRETE',
 'LEMBRETE:'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS'),1
 FROM agendamentos a JOIN servicos s ON s.id_servico=a.servico_fk
 JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN usuarios u ON u.id_usuario=c.usuario_fk
 JOIN whatsapp_conexoes w ON w.usuario_id=@id AND w.status='CONECTADO' AND w.lembretes
 JOIN whatsapp_consentimentos consent ON consent.usuario_id=@id AND consent.cliente_usuario_id=c.usuario_fk
 AND consent.categoria='UTILIDADE' AND consent.autorizado
 WHERE s.usuario_fk=@id AND u.tipo_usuario='CLIENTE' AND a.status_agendamento='AGENDADO'
 AND a.data_agendamento>@agora AND a.data_agendamento<=@agora+make_interval(hours=>w.horas_antecedencia)
 AND regexp_replace(coalesce(u.telefone_usuario,''),'[^0-9]','','g') ~ '^(55)?[1-9][0-9]9[0-9]{8}$'
 ON CONFLICT(usuario_id,identificador) DO NOTHING",db);
        cmd.Parameters.AddWithValue("id",id);
        cmd.Parameters.AddWithValue("agora",agora);
        var count=await cmd.ExecuteNonQueryAsync(ct);
        return Ok(new {preparados=count,enviosDisponiveis=false,tokensDescontados=0});
    }
}
