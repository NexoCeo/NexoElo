using Npgsql;
using SaaS.Domain.Rules;

namespace SaaS.Api.Services;

// Explicitly gated rollout. Unknown outcomes retain credits and are never retried.
public sealed class WhatsAppDispatchWorker : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory _scopes;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<WhatsAppDispatchWorker> _logger;
    public WhatsAppDispatchWorker(IConfiguration config,IServiceScopeFactory scopes,IHttpClientFactory http,ILogger<WhatsAppDispatchWorker> logger)
    {_config=config;_scopes=scopes;_http=http;_logger=logger;}
    private bool Enabled=>WhatsAppDispatchPolicy.Enabled(_config);
    private bool Allowed(int owner)=>WhatsAppDispatchPolicy.OwnerAllowed(_config,owner);
    private bool RecipientAllowed(int owner,Candidate c)=>WhatsAppDispatchPolicy.RecipientAllowed(_config,owner,c.Waba,c.Phone,c.Recipient);
    private NpgsqlConnection Connection()=>new(_config.GetConnectionString("DefaultConnection"));
    private sealed record Candidate(string EventId,string Key,string Waba,string Phone,string Cipher,string Recipient,string Customer,string Business,string? Service,DateTime? Date);
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        try {
            do {
                if(!Enabled)continue;
                try {await DispatchOwners(ct);}
                catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
                catch(Exception ex){_logger.LogWarning("WhatsApp dispatch cycle: {Type}",ex.GetType().Name);}
            } while(await timer.WaitForNextTickAsync(ct));
        } catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }

    private async Task<Candidate?> Load(NpgsqlConnection db,int owner,long id,string state,CancellationToken ct)
    {
        // Re-read current booking, ownership, preferences and opt-in; no cached recipient.
        // Recovery identifies a single inactivity cycle by the most recent completed visit.
        await using var cmd=new NpgsqlCommand(@"
 SELECT f.identificador,lower(f.evento),w.waba_id,w.phone_number_id,w.token_cifrado,
 cu.telefone_usuario,cu.nome_usuario,coalesce(nullif(e.nome_fantasia,''),u.nome_usuario),
 coalesce((SELECT string_agg(ms.nome_servico,' + ' ORDER BY aps.servico_fk)
 FROM agendamento_servicos aps JOIN servicos ms ON ms.id_servico=aps.servico_fk
 WHERE aps.agendamento_fk=a.id_agendamento AND ms.usuario_fk=f.usuario_id),s.nome_servico),a.data_agendamento
 FROM whatsapp_fila f
 JOIN whatsapp_conexoes w ON w.usuario_id=f.usuario_id AND w.status='CONECTADO'
 JOIN usuarios u ON u.id_usuario=f.usuario_id AND u.tipo_usuario IN ('EMPRESA','AUTONOMO')
 JOIN usuarios cu ON cu.id_usuario=f.cliente_usuario_id AND cu.tipo_usuario='CLIENTE'
 LEFT JOIN empresas e ON e.usuario_fk=u.id_usuario
 LEFT JOIN agendamentos a ON a.id_agendamento=f.agendamento_id
 LEFT JOIN servicos s ON s.id_servico=a.servico_fk
 LEFT JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN whatsapp_consentimentos k ON k.usuario_id=f.usuario_id AND k.cliente_usuario_id=f.cliente_usuario_id
 AND k.categoria=CASE WHEN f.evento='RECUPERACAO' THEN 'MARKETING' ELSE 'UTILIDADE' END AND k.autorizado
 WHERE f.id=@qid AND f.usuario_id=@owner AND f.estado=@estado
 AND ((f.evento='LEMBRETE' AND s.usuario_fk=f.usuario_id AND c.usuario_fk=f.cliente_usuario_id
 AND a.status_agendamento IN ('AGENDADO','CONFIRMADO')
 AND a.data_agendamento<=@agora+make_interval(hours=>@lead)
 AND a.data_agendamento>@agora+make_interval(hours=>@lead)-make_interval(mins=>@grace)
 AND f.criado_em<=((a.data_agendamento-make_interval(hours=>@lead)) AT TIME ZONE 'America/Sao_Paulo')
 AND f.identificador='LEMBRETE:'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS'))
 OR (f.evento IN ('CONFIRMACAO','CANCELAMENTO','REAGENDAMENTO')
 AND f.criado_em>now()-make_interval(mins=>@maxAge)
 AND s.usuario_fk=f.usuario_id AND c.usuario_fk=f.cliente_usuario_id
 AND ((f.evento='CANCELAMENTO' AND a.status_agendamento='CANCELADO')
 OR (f.evento IN ('CONFIRMACAO','REAGENDAMENTO') AND a.status_agendamento IN ('AGENDADO','CONFIRMADO') AND a.data_agendamento>@agora))
 AND f.identificador=lower(f.evento)||':'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS'))
 OR (f.evento='RECUPERACAO' AND EXISTS(
 SELECT 1 FROM agendamentos b JOIN servicos bs ON bs.id_servico=b.servico_fk
 JOIN clientes bc ON bc.id_cliente=b.cliente_fk
 WHERE bs.usuario_fk=f.usuario_id AND bc.usuario_fk=f.cliente_usuario_id AND b.status_agendamento='CONCLUIDO'
 GROUP BY bc.usuario_fk
 HAVING f.identificador='RECUPERACAO:'||bc.usuario_fk||':'||to_char(max(b.data_agendamento),'YYYYMMDDHH24MISS'))
 AND NOT EXISTS(SELECT 1 FROM agendamentos b JOIN servicos bs ON bs.id_servico=b.servico_fk
 JOIN clientes bc ON bc.id_cliente=b.cliente_fk WHERE bs.usuario_fk=f.usuario_id AND bc.usuario_fk=f.cliente_usuario_id
 AND b.status_agendamento='AGENDADO' AND b.data_agendamento>=@agora)
 AND NOT EXISTS(SELECT 1 FROM agendamentos b JOIN servicos bs ON bs.id_servico=b.servico_fk
 JOIN clientes bc ON bc.id_cliente=b.cliente_fk WHERE bs.usuario_fk=f.usuario_id AND bc.usuario_fk=f.cliente_usuario_id
 AND b.status_agendamento='CONCLUIDO' AND b.data_agendamento>=@agora-make_interval(months=>w.meses_recuperacao))))",db);
        cmd.Parameters.AddWithValue("qid",id);cmd.Parameters.AddWithValue("owner",owner);cmd.Parameters.AddWithValue("estado",state);
        cmd.Parameters.AddWithValue("agora",WhatsAppBookingClock.Now());
        cmd.Parameters.AddWithValue("lead",WhatsAppBookingClock.ReminderLeadHours);
        cmd.Parameters.AddWithValue("grace",WhatsAppBookingClock.ReminderGraceMinutes);
        cmd.Parameters.AddWithValue("maxAge",WhatsAppBookingClock.BookingEventMaxAgeMinutes);
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        if(!await rd.ReadAsync(ct))return null;
        var recipient=WhatsAppTemplateDispatch.NormalizePhone(rd.IsDBNull(5)?null:rd.GetString(5));
        if(recipient==null||rd.IsDBNull(6)||rd.IsDBNull(7))return null;
        return new Candidate(rd.GetString(0),rd.GetString(1),rd.GetString(2),rd.GetString(3),rd.GetString(4),
            recipient,rd.GetString(6),rd.GetString(7),rd.IsDBNull(8)?null:rd.GetString(8),rd.IsDBNull(9)?null:rd.GetDateTime(9));
    }
    private async Task DispatchOwners(CancellationToken ct)
    {
        var configured=_config.GetValue<int>("WhatsApp:DispatchAllowedUserId");
        if(configured>0)
        {
            if(Allowed(configured))await Cycle(configured,ct);
            return;
        }
        if(configured!=0||WhatsAppDispatchPolicy.TestMode(_config)||!_config.GetValue<bool>("WhatsApp:DispatchAllTenants"))return;
        var owners=new List<int>();
        await using(var db=Connection())
        {
            await db.OpenAsync(ct);
            await using var cmd=new NpgsqlCommand(@"SELECT DISTINCT f.usuario_id FROM whatsapp_fila f
 JOIN whatsapp_conexoes w ON w.usuario_id=f.usuario_id AND w.status='CONECTADO'
 WHERE f.estado='PREPARADO' AND f.agendado_para<=now()
 ORDER BY f.usuario_id",db);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            while(await rd.ReadAsync(ct))owners.Add(rd.GetInt32(0));
        }
        foreach(var owner in owners)
        {
            ct.ThrowIfCancellationRequested();
            if(!Allowed(owner))continue;
            try{await Cycle(owner,ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception ex){_logger.LogWarning("WhatsApp owner dispatch cycle: {Type}",ex.GetType().Name);}
        }
    }

    private async Task Cycle(int owner,CancellationToken ct)
    {
        await using var db=Connection();await db.OpenAsync(ct);
        await using(var gate=new NpgsqlCommand("SELECT pg_try_advisory_lock(8751,@owner)",db))
        {gate.Parameters.AddWithValue("owner",owner);if(!Convert.ToBoolean(await gate.ExecuteScalarAsync(ct)))return;}
        try {
            // A crash after reservation is conservatively considered uncertain. No automatic replay.
            await using(var stale=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='INCERTO',motivo='RESERVA_INTERROMPIDA',atualizado_em=now()
 WHERE usuario_id=@owner AND estado='RESERVADO' AND atualizado_em<now()-interval '10 minutes'",db))
            {stale.Parameters.AddWithValue("owner",owner);await stale.ExecuteNonQueryAsync(ct);}
            // Expire old booking notifications; do not dump accumulated messages after reconnect.
            await using(var expire=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='CANCELADO',motivo='EVENTO_EXPIRADO',atualizado_em=now()
 WHERE usuario_id=@owner AND estado='PREPARADO' AND wamid IS NULL
 AND evento IN ('CONFIRMACAO','CANCELAMENTO','REAGENDAMENTO')
 AND criado_em<=now()-make_interval(mins=>@maxAge)",db))
            {
                expire.Parameters.AddWithValue("owner",owner);
                expire.Parameters.AddWithValue("maxAge",WhatsAppBookingClock.BookingEventMaxAgeMinutes);
                await expire.ExecuteNonQueryAsync(ct);
            }
            // Correct unsent legacy reminders queued too early. Never replay an already-sent item.
            await using(var schedule=new NpgsqlCommand(@"UPDATE whatsapp_fila f SET
 agendado_para=(a.data_agendamento-make_interval(hours=>@lead)) AT TIME ZONE 'America/Sao_Paulo',
 atualizado_em=now()
 FROM agendamentos a
 WHERE f.usuario_id=@owner AND f.estado='PREPARADO' AND f.evento='LEMBRETE' AND f.wamid IS NULL
 AND a.id_agendamento=f.agendamento_id AND a.status_agendamento IN ('AGENDADO','CONFIRMADO')
 AND f.identificador='LEMBRETE:'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS')
 AND f.agendado_para<((a.data_agendamento-make_interval(hours=>@lead)) AT TIME ZONE 'America/Sao_Paulo')",db))
            {
                schedule.Parameters.AddWithValue("owner",owner);
                schedule.Parameters.AddWithValue("lead",WhatsAppBookingClock.ReminderLeadHours);
                await schedule.ExecuteNonQueryAsync(ct);
            }
            var ids=new List<long>();
            await using(var list=new NpgsqlCommand(@"SELECT id FROM whatsapp_fila WHERE usuario_id=@owner AND estado='PREPARADO'
 AND evento IN ('LEMBRETE','RECUPERACAO','CONFIRMACAO','CANCELAMENTO','REAGENDAMENTO') AND agendado_para<=now()
 AND (evento<>'LEMBRETE' OR NOT EXISTS(
     SELECT 1 FROM agendamentos a JOIN whatsapp_conexoes w ON w.usuario_id=whatsapp_fila.usuario_id
     WHERE a.id_agendamento=whatsapp_fila.agendamento_id
       AND a.status_agendamento IN ('AGENDADO','CONFIRMADO')
       AND whatsapp_fila.identificador='LEMBRETE:'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS')
       AND a.data_agendamento>@agora+make_interval(hours=>@lead)))
 ORDER BY agendado_para,id LIMIT 20",db))
            {
                list.Parameters.AddWithValue("owner",owner);
                list.Parameters.AddWithValue("agora",WhatsAppBookingClock.Now());
                list.Parameters.AddWithValue("lead",WhatsAppBookingClock.ReminderLeadHours);
                await using var rd=await list.ExecuteReaderAsync(ct);
                while(await rd.ReadAsync(ct))ids.Add(rd.GetInt64(0));
            }
            foreach(var id in ids)
            {
                if(!Allowed(owner))break;
                try{await Process(db,owner,id,ct);}
                catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
                catch(Exception ex){_logger.LogWarning("WhatsApp queue item failed: {Type}",ex.GetType().Name);}
            }
        } finally {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(8751,@owner)",db);
            unlock.Parameters.AddWithValue("owner",owner);await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
    private async Task Process(NpgsqlConnection db,int owner,long id,CancellationToken ct)
    {
        var c=await Load(db,owner,id,"PREPARADO",ct);
        if(c==null){await CancelPrepared(db,owner,id,ct);return;}
        if(c.Key=="lembrete" && (c.Date==null || !WhatsAppBookingClock.ReminderIsDue(c.Date.Value,WhatsAppBookingClock.Now())))
        {await CancelPrepared(db,owner,id,ct);return;}
        if(!RecipientAllowed(owner,c)){await Defer(db,owner,id,"DESTINATARIO_FORA_DO_MODO_AUTORIZADO",ct);return;}
        var model=WhatsAppTemplateCatalog.Find(c.Key);
        if(model==null)return;
        using var scope=_scopes.CreateScope();
        var plans=scope.ServiceProvider.GetRequiredService<PlanoAcessoService>();
        var plan=await plans.ConsultarAsync(owner);
        if(WhatsAppPlano.LimiteMensal(plan.Plano,plan.AcessoAtivo)==0 ||
           (model.Category=="MARKETING"&&WhatsAppPlano.LimiteMarketing(plan.Plano,plan.AcessoAtivo)==0))
        {await Defer(db,owner,id,"PLANO_SEM_ACESSO",ct);return;}
        var parameters=WhatsAppTemplateDispatch.Parameters(c.Key,c.Customer,c.Business,c.Service,c.Date);
        var token=scope.ServiceProvider.GetRequiredService<WhatsAppStore>().DecryptToken(c.Cipher);
        var sender=new WhatsAppTemplateDispatch(_http,_config);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        bool approved;
        try{approved=await sender.ApprovedAsync(c.Waba,c.Phone,token,model,timeout.Token);}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {await Defer(db,owner,id,"CONSULTA_META_INDISPONIVEL",ct);return;}
        catch(HttpRequestException)
        {await Defer(db,owner,id,"CONSULTA_META_INDISPONIVEL",ct);return;}
        catch(System.Text.Json.JsonException)
        {await Defer(db,owner,id,"CONSULTA_META_INDISPONIVEL",ct);return;}
        if(!approved)
        {
            await Defer(db,owner,id,"AGUARDANDO_MODELO_APROVADO",ct);
            return;
        }
        if(!Allowed(owner))return;
        var reservation=new WhatsAppTokenReservation(_config,plans);
        if(!await reservation.ReserveAsync(owner,c.EventId,model.Category=="MARKETING",ct))
        {await Defer(db,owner,id,"RESERVA_INDISPONIVEL",ct);return;}
        // If anything changed before POST, safely release the debit; no request was made.
        var current=await Load(db,owner,id,"RESERVADO",ct);
        if(current!=c||!Allowed(owner)||!RecipientAllowed(owner,c))
        {await CancelBeforeSend(db,owner,id,c.EventId,ct);return;}
        // Persist uncertainty BEFORE calling Meta to prevent a crash-induced duplicate.
        await using(var mark=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='INCERTO',phone_number_id=@phone,motivo='ENVIO_INICIADO',atualizado_em=now()
 WHERE id=@id AND usuario_id=@owner AND estado='RESERVADO'",db))
        {
            mark.Parameters.AddWithValue("phone",c.Phone);mark.Parameters.AddWithValue("id",id);mark.Parameters.AddWithValue("owner",owner);
            if(await mark.ExecuteNonQueryAsync(ct)!=1)return;
        }
        using var sendTimeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        sendTimeout.CancelAfter(TimeSpan.FromSeconds(20));
        var result=await sender.SendAsync(c.Phone,token,c.Recipient,model,parameters,sendTimeout.Token);
        await using(var finish=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado=@state,wamid=@wamid,motivo=@motivo,atualizado_em=now()
 WHERE id=@id AND usuario_id=@owner AND estado='INCERTO'",db))
        {
            finish.Parameters.AddWithValue("state",result.State=="ACEITO"?"ACEITO":"INCERTO");
            finish.Parameters.Add("wamid",NpgsqlTypes.NpgsqlDbType.Text).Value=(object?)result.Wamid??DBNull.Value;
            finish.Parameters.AddWithValue("motivo",result.State=="ACEITO"?"ACEITO_META":"RECONCILIACAO_NECESSARIA");
            finish.Parameters.AddWithValue("id",id);finish.Parameters.AddWithValue("owner",owner);
            await finish.ExecuteNonQueryAsync(CancellationToken.None);
        }
        if(result.Wamid!=null)await scope.ServiceProvider.GetRequiredService<WhatsAppStore>().ReconcileQueueAsync(c.Phone,result.Wamid);
    }
    private static async Task Defer(NpgsqlConnection db,int owner,long id,string reason,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(@"UPDATE whatsapp_fila SET motivo=@reason,agendado_para=now()+CASE WHEN evento='RECUPERACAO' THEN interval '15 minutes' ELSE interval '1 minute' END,atualizado_em=now()
 WHERE id=@id AND usuario_id=@owner AND estado='PREPARADO'",db);
        cmd.Parameters.AddWithValue("reason",reason);cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("owner",owner);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task CancelPrepared(NpgsqlConnection db,int owner,long id,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='CANCELADO',motivo='INELEGIVEL',atualizado_em=now()
 WHERE id=@id AND usuario_id=@owner AND estado='PREPARADO'",db);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("owner",owner);await cmd.ExecuteNonQueryAsync(ct);
    }
    private static async Task CancelBeforeSend(NpgsqlConnection db,int owner,long id,string eventId,CancellationToken ct)
    {
        await using var tx=await db.BeginTransactionAsync(ct);
        await using(var gate=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8749,@owner)",db,tx))
        {gate.Parameters.AddWithValue("owner",owner);await gate.ExecuteNonQueryAsync(ct);}
        await using(var cmd=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='CANCELADO',motivo='ALTERADO_ANTES_ENVIO',atualizado_em=now()
 WHERE id=@id AND usuario_id=@owner AND estado='RESERVADO'",db,tx))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("owner",owner);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)return;
        }
        await using(var del=new NpgsqlCommand("DELETE FROM whatsapp_consumo_tokens WHERE usuario_id=@owner AND identificador=@event",db,tx))
        {del.Parameters.AddWithValue("owner",owner);del.Parameters.AddWithValue("event",eventId);await del.ExecuteNonQueryAsync(ct);}
        await tx.CommitAsync(ct);
    }
}
