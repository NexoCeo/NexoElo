using Npgsql;
using SaaS.Domain.Rules;

namespace SaaS.Api.Services;

// Preparation only. No Graph API calls or token debits.
public sealed class WhatsAppAutomationWorker : BackgroundService
{
    private readonly IConfiguration _config;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<WhatsAppAutomationWorker> _logger;
    public WhatsAppAutomationWorker(IConfiguration config,IServiceScopeFactory scopes,ILogger<WhatsAppAutomationWorker> logger)
    { _config=config; _scopes=scopes; _logger=logger; }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            do
            {
                if(!_config.GetValue<bool>("WhatsApp:Enabled") || !_config.GetValue<bool>("WhatsApp:AutomationPreparationEnabled"))continue;
                try { await Cycle(stoppingToken); }
                catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
                catch(Exception ex){_logger.LogWarning("WhatsApp preparation cycle failed: {Type}",ex.GetType().Name);}
            } while(await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
    }

    private async Task Cycle(CancellationToken ct)
    {
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        await using(var check=new NpgsqlCommand("SELECT to_regclass('public.whatsapp_fila') IS NOT NULL AND to_regclass('public.whatsapp_consentimentos') IS NOT NULL",db))
            if(!Convert.ToBoolean(await check.ExecuteScalarAsync(ct)))return;
        // Only one preparation cycle across replicas. Connection disposal releases lock.
        await using(var gate=new NpgsqlCommand("SELECT pg_try_advisory_lock(8750,1)",db))
            if(!Convert.ToBoolean(await gate.ExecuteScalarAsync(ct)))return;
        try
        {
            var ids=new List<int>();
            await using(var cmd=new NpgsqlCommand("SELECT usuario_id FROM whatsapp_conexoes WHERE status='CONECTADO' ORDER BY usuario_id",db))
            await using(var rd=await cmd.ExecuteReaderAsync(ct))
                while(await rd.ReadAsync(ct))ids.Add(rd.GetInt32(0));
            var now=DateTime.SpecifyKind(DateTime.UtcNow,DateTimeKind.Unspecified);
            // Cancel expired, modified or no longer authorized prepared reminders.
            await using(var cmd=new NpgsqlCommand(@"
 UPDATE whatsapp_fila f SET estado='CANCELADO',atualizado_em=now()
 WHERE f.estado='PREPARADO' AND f.evento='LEMBRETE' AND NOT EXISTS(
 SELECT 1 FROM agendamentos a JOIN servicos s ON s.id_servico=a.servico_fk
 JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN usuarios u ON u.id_usuario=c.usuario_fk
 JOIN whatsapp_conexoes w ON w.usuario_id=f.usuario_id AND w.status='CONECTADO'
 JOIN whatsapp_consentimentos k ON k.usuario_id=f.usuario_id AND k.cliente_usuario_id=f.cliente_usuario_id AND k.categoria='UTILIDADE' AND k.autorizado
 WHERE a.id_agendamento=f.agendamento_id AND s.usuario_fk=f.usuario_id AND c.usuario_fk=f.cliente_usuario_id
 AND a.status_agendamento='AGENDADO' AND a.data_agendamento>@agora
 AND f.identificador='LEMBRETE:'||a.id_agendamento||':'||to_char(a.data_agendamento,'YYYYMMDDHH24MISS')
 AND regexp_replace(coalesce(u.telefone_usuario,''),'[^0-9]','','g') ~ '^(55)?[1-9][0-9]9[0-9]{8}$')",db))
            {
                cmd.Parameters.AddWithValue("agora",now);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            foreach(var id in ids)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var scope=_scopes.CreateScope();
                    var planos=scope.ServiceProvider.GetRequiredService<PlanoAcessoService>();
                    var plano=await planos.ConsultarAsync(id);
                    if(WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo)>0)
                        await new WhatsAppReminderPreparation(_config).PrepareAsync(id,ct);
                    if(WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo)>0)
                    {
                        var end=DateTimeOffset.UtcNow;
                        await using var period=new NpgsqlCommand("SELECT meses_recuperacao FROM whatsapp_conexoes WHERE usuario_id=@id",db);
                        period.Parameters.AddWithValue("id",id);
                        var months=await period.ExecuteScalarAsync(ct);
                        if(months is int m && m is 3 or 6 or 12 or 24)
                            await new WhatsAppRecoveryPreparation(_config).PrepareAsync(id,end.AddMonths(-m),end,ct);
                    }
                }
                catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
                catch(Exception ex){_logger.LogWarning("WhatsApp owner preparation failed: {Type}",ex.GetType().Name);}
            }
        }
        finally
        {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(8750,1)",db);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
