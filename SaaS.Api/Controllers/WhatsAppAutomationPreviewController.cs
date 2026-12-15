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
    public async Task<IActionResult> Preview([FromQuery]int dias=90)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(dias is <30 or >365)return BadRequest(new {erro="Período deve estar entre 30 e 365 dias."});
        var plano=await _planos.ConsultarAsync(id);
        var limite=WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo);
        if(limite==0)return StatusCode(403,new {erro="WhatsApp indisponível neste plano."});
        var marketing=WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)>0;
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        var agora=DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow,"America/Sao_Paulo").DateTime,DateTimeKind.Unspecified);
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
        long lembretes=0,inativos=0;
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
                var data=rd.GetDateTime(3);
                samples.Add(new {cliente=rd.GetString(0),servico=rd.GetString(1),estabelecimento=rd.GetString(2),
                    data=data.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture),hora=data.ToString("HH:mm",CultureInfo.InvariantCulture)});
            }
        }
        if(marketing)
        {
            await using var cmd=new NpgsqlCommand(baseSql+@"
 SELECT count(*)::bigint FROM (
 SELECT cliente_id FROM validos WHERE status='CONCLUIDO' AND data<=@agora AND celular IS NOT NULL
 GROUP BY cliente_id HAVING max(data)<=@corte
 AND NOT EXISTS(SELECT 1 FROM base b WHERE b.cliente_id=validos.cliente_id AND b.status='AGENDADO' AND b.data>=@agora)
 ) candidatos",db);
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("agora",agora);cmd.Parameters.AddWithValue("corte",agora.AddDays(-dias));
            inativos=Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
        }
        return Ok(new {dias,marketingPermitido=marketing,lembretes24h=lembretes,inativosPotenciais=marketing?(long?)inativos:null,
            exemplosLembrete=samples,enviosDisponiveis=false,consentimentoValidado=false});
    }
}
