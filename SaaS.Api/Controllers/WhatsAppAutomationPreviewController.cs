using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Domain.Rules;

namespace SaaS.Api.Controllers;

// Somente leitura: nenhuma mensagem, reserva ou alteração de agendamento.
[ApiController]
[Route("api/WhatsappBusiness/automacoes")]
[Authorize(Roles="EMPRESA,AUTONOMO")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class WhatsAppAutomationPreviewController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly PlanoAcessoService _planos;
    public WhatsAppAutomationPreviewController(IConfiguration config,PlanoAcessoService planos)
    { _config=config; _planos=planos; }

    [HttpGet("previa")]
    public async Task<IActionResult> Preview([FromQuery] DateTimeOffset? inicioPeriodo=null,[FromQuery] DateTimeOffset? fimPeriodo=null)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(inicioPeriodo.HasValue!=fimPeriodo.HasValue || (inicioPeriodo.HasValue && (fimPeriodo!.Value<=inicioPeriodo.Value || (fimPeriodo.Value-inicioPeriodo.Value).TotalDays>733)))
            return BadRequest(new {erro="Período inválido. Informe um intervalo de até 24 meses."});
        var plano=await _planos.ConsultarAsync(id);
        var limite=WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo);
        if(limite==0)return StatusCode(403,new {erro="WhatsApp indisponível neste plano."});
        var marketing=WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)>0;
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        var agora=DateTime.SpecifyKind(DateTime.UtcNow,DateTimeKind.Unspecified);
        // O titular é o proprietário do serviço, não o profissional executor.
        // Dados de serviços adicionais também são filtrados pelo titular.
        const string baseSql=@"
WITH base AS (
 SELECT a.id_agendamento,c.usuario_fk AS cliente_id,cu.nome_usuario AS cliente,
 cu.telefone_usuario AS telefone,coalesce(nullif(e.nome_fantasia,''),u.nome_usuario) AS estabelecimento,
 coalesce((SELECT string_agg(ms.nome_servico,' + ' ORDER BY aps.servico_fk)
 FROM agendamento_servicos aps JOIN servicos ms ON ms.id_servico=aps.servico_fk
 WHERE aps.agendamento_fk=a.id_agendamento AND ms.usuario_fk=@id),s.nome_servico) AS servico,
 a.data_agendamento AS data,a.status_agendamento AS status
 FROM agendamentos a JOIN servicos s ON s.id_servico=a.servico_fk
 JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN usuarios cu ON cu.id_usuario=c.usuario_fk
 JOIN usuarios u ON u.id_usuario=s.usuario_fk
 LEFT JOIN empresas e ON e.usuario_fk=u.id_usuario
 WHERE s.usuario_fk=@id AND cu.tipo_usuario='CLIENTE'
), contatos AS (
 SELECT *,regexp_replace(coalesce(telefone,''),'[^0-9]','','g') AS digitos FROM base
), validos AS (
 SELECT *,CASE WHEN digitos ~ '^55[1-9][0-9]9[0-9]{8}$' THEN digitos
 WHEN digitos ~ '^[1-9][0-9]9[0-9]{8}$' THEN '55'||digitos ELSE NULL END AS celular
 FROM contatos
)";
        var samples=new List<object>();
        long lembretes=0;
        long? inativos=null, inativosMetricas=null;
        await using(var cmd=new NpgsqlCommand(baseSql+@"
 SELECT cliente,servico,estabelecimento,data,count(*) OVER()::bigint
 FROM validos WHERE status='AGENDADO' AND data>@agora AND data<=@fim AND celular IS NOT NULL
 ORDER BY data,id_agendamento LIMIT 5",db))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("agora",agora);cmd.Parameters.AddWithValue("fim",agora.AddHours(24));
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))
            {
                lembretes=rd.GetInt64(4);
                var data=TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(rd.GetDateTime(3),DateTimeKind.Utc),TimeZoneInfo.FindSystemTimeZoneById("America/Sao_Paulo"));
                samples.Add(new {cliente=rd.GetString(0),servico=rd.GetString(1),estabelecimento=rd.GetString(2),
                    data=data.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture),hora=data.ToString("HH:mm",CultureInfo.InvariantCulture)});
            }
        }
        if(marketing && inicioPeriodo.HasValue)
        {
            // Mesma fonte e mesmos parâmetros do endpoint de métricas.
            // O resultado histórico não autoriza contato: verificamos retornos posteriores,
            // telefone e agendamentos futuros no escopo do estabelecimento.
            var inicio=DateTime.SpecifyKind(inicioPeriodo.Value.UtcDateTime,DateTimeKind.Unspecified);
            var fim=DateTime.SpecifyKind(fimPeriodo!.Value.UtcDateTime,DateTimeKind.Unspecified);
            await using var cmd=new NpgsqlCommand(@"
 WITH segmentos(cliente_fk,nome,atuais,anteriores,ultimo,segmento,dias_retorno,retornos) AS (
 "+CustomerRecurrenceQuery.Sql+@"
 ), inativos AS (
 SELECT cliente_fk,ultimo FROM segmentos WHERE segmento='inactive'
 )
 SELECT count(*)::bigint, count(*) FILTER (WHERE
 cu.tipo_usuario='CLIENTE'
 AND regexp_replace(coalesce(cu.telefone_usuario,''),'[^0-9]','','g') ~ '^(55)?[1-9][0-9]9[0-9]{8}$'
 AND EXISTS(SELECT 1 FROM agendamentos a JOIN servicos s ON s.id_servico=a.servico_fk
 WHERE a.cliente_fk=i.cliente_fk AND s.usuario_fk=@UsuarioId AND a.status_agendamento='CONCLUIDO' AND a.data_agendamento<@Inicio)
 AND NOT EXISTS(SELECT 1 FROM agendamentos a JOIN servicos s ON s.id_servico=a.servico_fk
 WHERE a.cliente_fk=i.cliente_fk AND (s.usuario_fk=@UsuarioId OR a.prestador_fk=@UsuarioId)
 AND ((a.status_agendamento='CONCLUIDO' AND a.data_agendamento>=@Inicio)
 OR (a.status_agendamento='AGENDADO' AND a.data_agendamento>=@agora)))
 )::bigint
 FROM inativos i LEFT JOIN clientes cl ON cl.id_cliente=i.cliente_fk
 LEFT JOIN usuarios cu ON cu.id_usuario=cl.usuario_fk",db);
            cmd.Parameters.AddWithValue("UsuarioId",id);
            cmd.Parameters.AddWithValue("Inicio",inicio);
            cmd.Parameters.AddWithValue("Fim",fim);
            cmd.Parameters.Add("ProfissionalId",NpgsqlTypes.NpgsqlDbType.Integer).Value=DBNull.Value;
            cmd.Parameters.AddWithValue("agora",agora);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            if(await rd.ReadAsync(ct)){inativosMetricas=rd.GetInt64(0);inativos=rd.GetInt64(1);}
        }
        return Ok(new {marketingPermitido=marketing,lembretes24h=lembretes,inativosMetricas,inativosPotenciais=inativos,
            exemplosLembrete=samples,enviosDisponiveis=false,consentimentoValidado=false});
    }
}
