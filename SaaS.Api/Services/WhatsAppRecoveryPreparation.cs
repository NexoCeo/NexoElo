using Npgsql;
namespace SaaS.Api.Services;

public sealed class WhatsAppRecoveryPreparation
{
    private readonly IConfiguration _config;
    public WhatsAppRecoveryPreparation(IConfiguration config)=>_config=config;
    public async Task<int> PrepareAsync(int id,DateTimeOffset inicioPeriodo,DateTimeOffset fimPeriodo,CancellationToken ct)
    {
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        var agora=DateTime.SpecifyKind(DateTime.UtcNow,DateTimeKind.Unspecified);
        await using var cmd=new NpgsqlCommand(@"
 WITH segmentos(cliente_fk,nome,atuais,anteriores,ultimo,segmento,dias_retorno,retornos) AS (
 "+CustomerRecurrenceQuery.Sql+@"
 ), elegiveis AS (
 SELECT cl.usuario_fk AS cliente, max(a.data_agendamento) AS ultimo
 FROM segmentos i JOIN clientes cl ON cl.id_cliente=i.cliente_fk
 JOIN usuarios cu ON cu.id_usuario=cl.usuario_fk
 JOIN agendamentos a ON a.cliente_fk=i.cliente_fk
 JOIN servicos s ON s.id_servico=a.servico_fk AND s.usuario_fk=@UsuarioId
 JOIN whatsapp_conexoes w ON w.usuario_id=@UsuarioId AND w.status='CONECTADO' AND w.promocoes
 JOIN whatsapp_consentimentos consent ON consent.usuario_id=@UsuarioId AND consent.cliente_usuario_id=cl.usuario_fk
 AND consent.categoria='MARKETING' AND consent.autorizado
 WHERE i.segmento='inactive' AND a.status_agendamento='CONCLUIDO' AND a.data_agendamento<@Inicio
 AND cu.tipo_usuario='CLIENTE'
 AND regexp_replace(coalesce(cu.telefone_usuario,''),'[^0-9]','','g') ~ '^(55)?[1-9][0-9]9[0-9]{8}$'
 AND NOT EXISTS(SELECT 1 FROM agendamentos b JOIN servicos bs ON bs.id_servico=b.servico_fk
 JOIN clientes bc ON bc.id_cliente=b.cliente_fk
 WHERE bc.usuario_fk=cl.usuario_fk AND (bs.usuario_fk=@UsuarioId OR b.prestador_fk=@UsuarioId)
 AND ((b.status_agendamento='CONCLUIDO' AND b.data_agendamento>=@Inicio)
 OR (b.status_agendamento='AGENDADO' AND b.data_agendamento>=@agora)))
 GROUP BY cl.usuario_fk
 )
 INSERT INTO whatsapp_fila(usuario_id,cliente_usuario_id,evento,identificador,tokens)
 SELECT @UsuarioId,cliente,'RECUPERACAO','RECUPERACAO:'||cliente||':'||to_char(ultimo,'YYYYMMDDHH24MISS'),10
 FROM elegiveis ON CONFLICT(usuario_id,identificador) DO NOTHING",db);
        cmd.Parameters.AddWithValue("UsuarioId",id);
        cmd.Parameters.AddWithValue("Inicio",DateTime.SpecifyKind(inicioPeriodo.UtcDateTime,DateTimeKind.Unspecified));
        cmd.Parameters.AddWithValue("Fim",DateTime.SpecifyKind(fimPeriodo.UtcDateTime,DateTimeKind.Unspecified));
        cmd.Parameters.Add("ProfissionalId",NpgsqlTypes.NpgsqlDbType.Integer).Value=DBNull.Value;
        cmd.Parameters.AddWithValue("agora",agora);
        var count=await cmd.ExecuteNonQueryAsync(ct);
        return count;
    }
}
