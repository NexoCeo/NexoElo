using Npgsql;
namespace SaaS.Api.Services;

public sealed class WhatsAppReminderPreparation
{
    private readonly IConfiguration _config;
    public WhatsAppReminderPreparation(IConfiguration config)=>_config=config;
    public async Task<int> PrepareAsync(int id,CancellationToken ct)
    {
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        var agora=DateTime.SpecifyKind(DateTime.UtcNow,DateTimeKind.Unspecified);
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
        return count;
    }
}
