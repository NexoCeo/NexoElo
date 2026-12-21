using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;
using SaaS.Domain.Rules;

namespace SaaS.Api.Services;

// Tokens armazenados com AES-GCM e chave separada do banco.
public sealed class WhatsAppStore
{
    private readonly IConfiguration _config;
    public WhatsAppStore(IConfiguration config) => _config = config;
    private NpgsqlConnection Connection() => new(_config.GetConnectionString("DefaultConnection"));
    private byte[] Key()
    {
        var raw = _config["WhatsApp:EncryptionKey"];
        if (string.IsNullOrWhiteSpace(raw)) throw new InvalidOperationException("WhatsApp:EncryptionKey ausente.");
        var bytes = Convert.FromBase64String(raw);
        if (bytes.Length != 32) throw new InvalidOperationException("WhatsApp:EncryptionKey exige 32 bytes Base64.");
        return bytes;
    }
    private string Encrypt(string token)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16]; var data = Encoding.UTF8.GetBytes(token);
        var cipher = new byte[data.Length];
        using var aes = new AesGcm(Key(),16);
        aes.Encrypt(nonce,data,cipher,tag);
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }
    internal string EncryptForTestConnection(string token)=>Encrypt(token);
    internal string DecryptToken(string encrypted)
    {
        var bytes=Convert.FromBase64String(encrypted);
        if(bytes.Length<=28)throw new CryptographicException("Invalid encrypted token");
        var plain=new byte[bytes.Length-28];
        using var aes=new AesGcm(Key(),16);
        try {aes.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(28),bytes.AsSpan(12,16),plain);return Encoding.UTF8.GetString(plain);}
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
    public async Task SaveConnection(int userId,string waba,string phone,string token,string? displayNumber,string? displayName)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Token vazio.");
        await using var db = Connection(); await db.OpenAsync();
        await using var cmd = new NpgsqlCommand(@"
INSERT INTO whatsapp_conexoes(usuario_id,waba_id,phone_number_id,token_cifrado,numero,nome_exibicao,status,horas_antecedencia)
VALUES(@user,@waba,@phone,@token,@numero,@nome,'CONECTADO',@lead)
ON CONFLICT(usuario_id) DO UPDATE SET
 waba_id=excluded.waba_id,phone_number_id=excluded.phone_number_id,
 token_cifrado=excluded.token_cifrado,numero=excluded.numero,
 nome_exibicao=excluded.nome_exibicao,status='CONECTADO',horas_antecedencia=excluded.horas_antecedencia,atualizado_em=now()",db);
        cmd.Parameters.AddWithValue("lead",WhatsAppBookingClock.ReminderLeadHours);
        cmd.Parameters.AddWithValue("user",userId);cmd.Parameters.AddWithValue("waba",waba);
        cmd.Parameters.AddWithValue("phone",phone);cmd.Parameters.AddWithValue("token",Encrypt(token));
        cmd.Parameters.AddWithValue("numero",(object?)displayNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("nome",(object?)displayName ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
    public async Task<object> Status(int userId,int limite,int limiteMarketing,bool integracaoDisponivel)
    {
        await using var db=Connection(); await db.OpenAsync();
        var competencia=WhatsAppPlano.Competencia(DateTimeOffset.UtcNow);
        long usados,marketingUsados;
        await using(var consumo=new NpgsqlCommand(@"SELECT COALESCE(SUM(tokens),0)::bigint, COALESCE(SUM(tokens) FILTER (WHERE to_jsonb(whatsapp_consumo_tokens)->>'categoria'='MARKETING'),0)::bigint FROM whatsapp_consumo_tokens
            WHERE usuario_id=@id AND competencia=@mes",db))
        {
            consumo.Parameters.AddWithValue("id",userId);
            consumo.Parameters.AddWithValue("mes",competencia);
            await using var leitor=await consumo.ExecuteReaderAsync();
            await leitor.ReadAsync(); usados=leitor.GetInt64(0); marketingUsados=leitor.GetInt64(1);
        }
        var tokens=new {limite,usados,disponiveis=Math.Max(0L,limite-usados),
            marketing=new {limite=limiteMarketing,usados=marketingUsados,disponiveis=Math.Min(Math.Max(0L,limiteMarketing-marketingUsados),Math.Max(0L,limite-usados)),custoPorMensagem=WhatsAppPlano.CustoMarketing},
            custoUtilidade=WhatsAppPlano.CustoUtilidade,competencia=competencia.ToString("yyyy-MM"),renovaEm=competencia.AddMonths(1).ToString("yyyy-MM-dd")};
        long enviadas=0,entregues=0,falhas=0,pendentes=0;
        await using(var check=new NpgsqlCommand("SELECT to_regclass('public.whatsapp_fila') IS NOT NULL",db))
        if(Convert.ToBoolean(await check.ExecuteScalarAsync()))
        {
            await using var stats=new NpgsqlCommand(@"SELECT count(*) FILTER(WHERE wamid IS NOT NULL),count(*) FILTER(WHERE estado IN ('ENTREGUE','LIDO')),count(*) FILTER(WHERE estado='FALHOU'),count(*) FILTER(WHERE estado IN ('PREPARADO','RESERVADO','INCERTO')) FROM whatsapp_fila WHERE usuario_id=@id AND criado_em>=date_trunc('month',now() AT TIME ZONE 'America/Sao_Paulo') AT TIME ZONE 'America/Sao_Paulo'",db);
            stats.Parameters.AddWithValue("id",userId);
            await using var sr=await stats.ExecuteReaderAsync();await sr.ReadAsync();
            enviadas=sr.GetInt64(0);entregues=sr.GetInt64(1);falhas=sr.GetInt64(2);pendentes=sr.GetInt64(3);
        }
        var estimado=(usados-marketingUsados)*_config.GetValue<decimal>("WhatsApp:UtilityCostCeilingBrl")+(decimal)marketingUsados/WhatsAppPlano.CustoMarketing*_config.GetValue<decimal>("WhatsApp:MarketingCostCeilingBrl");
        await using var cmd=new NpgsqlCommand(@"SELECT numero,nome_exibicao,status,confirmacoes,lembretes,promocoes,horas_antecedencia,limite_mensal_reais FROM whatsapp_conexoes WHERE usuario_id=@id",db);
        cmd.Parameters.AddWithValue("id",userId);
        await using var rd=await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return new {conectado=false,status="NAO_CONFIGURADO",faturamento="META_DIRETO",confirmacoes=false,lembretes=false,promocoes=false,consumoMes=estimado,mensagensEnviadas=enviadas,mensagensEntregues=entregues,mensagensFalhas=falhas,mensagensPendentes=pendentes,integracaoDisponivel,tokens,enviosDisponiveis=false};
        return new {conectado=rd.GetString(2)=="CONECTADO",numero=rd.IsDBNull(0)?null:rd.GetString(0),nomeExibicao=rd.IsDBNull(1)?null:rd.GetString(1),status=rd.GetString(2),faturamento="META_DIRETO",
          confirmacoes=rd.GetString(2)=="CONECTADO" && limite>0,lembretes=rd.GetString(2)=="CONECTADO" && limite>0,promocoes=rd.GetString(2)=="CONECTADO" && limiteMarketing>0,horasAntecedencia=WhatsAppBookingClock.ReminderLeadHours,limiteMensalReais=rd.GetDecimal(7),
          consumoMes=estimado,mensagensEnviadas=enviadas,mensagensEntregues=entregues,mensagensFalhas=falhas,mensagensPendentes=pendentes,integracaoDisponivel,tokens,enviosDisponiveis=rd.GetString(2)=="CONECTADO" && limite>0 && rd.GetDecimal(7)>0 && WhatsAppDispatchPolicy.CommercialAvailable(_config,userId)};
    }
    public async Task UpdatePreferences(int id,bool confirmations,bool reminders,bool marketing,int hours,decimal limit)
    {
        await using var db=Connection();await db.OpenAsync();
        await using var cmd=new NpgsqlCommand(@"UPDATE whatsapp_conexoes SET confirmacoes=@c,lembretes=@l,promocoes=@p,horas_antecedencia=@h,limite_mensal_reais=@m,atualizado_em=now() WHERE usuario_id=@id",db);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("c",confirmations);cmd.Parameters.AddWithValue("l",reminders);cmd.Parameters.AddWithValue("p",marketing);cmd.Parameters.AddWithValue("h",WhatsAppBookingClock.ReminderLeadHours);cmd.Parameters.AddWithValue("m",limit);
        if(await cmd.ExecuteNonQueryAsync()==0) throw new KeyNotFoundException("Conexao nao encontrada.");
    }
    public async Task Disconnect(int id)
    {
        await using var db=Connection(); await db.OpenAsync();
        await using var cmd=new NpgsqlCommand("DELETE FROM whatsapp_conexoes WHERE usuario_id=@id",db);
        cmd.Parameters.AddWithValue("id",id); await cmd.ExecuteNonQueryAsync();
    }
    public async Task SaveWebhook(string id,string? phone,string? wamid,string type,string? state)
    {
        await using var db=Connection();await db.OpenAsync();
        await using var cmd=new NpgsqlCommand(@"INSERT INTO whatsapp_eventos(identificador,phone_number_id,wamid,tipo,estado) VALUES(@id,@phone,@wamid,@type,@state) ON CONFLICT(identificador) DO NOTHING",db);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("phone",(object?)phone??DBNull.Value);
        cmd.Parameters.AddWithValue("wamid",(object?)wamid??DBNull.Value);cmd.Parameters.AddWithValue("type",type);cmd.Parameters.AddWithValue("state",(object?)state??DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }

    // Status reconciliation is independent of webhook arrival order.
    public async Task ReconcileQueueAsync(string? phone,string? wamid)
    {
        if(string.IsNullOrWhiteSpace(phone)||string.IsNullOrWhiteSpace(wamid))return;
        await using var db=Connection();await db.OpenAsync();
        await using(var exists=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='whatsapp_fila' AND column_name='phone_number_id')",db))
            if(!Convert.ToBoolean(await exists.ExecuteScalarAsync()))return;
        await using var cmd=new NpgsqlCommand(@"
 UPDATE whatsapp_fila f SET estado=CASE
 WHEN EXISTS(SELECT 1 FROM whatsapp_eventos e WHERE e.phone_number_id=f.phone_number_id AND e.wamid=f.wamid AND e.tipo='status' AND e.estado='read') THEN 'LIDO'
 WHEN EXISTS(SELECT 1 FROM whatsapp_eventos e WHERE e.phone_number_id=f.phone_number_id AND e.wamid=f.wamid AND e.tipo='status' AND e.estado='delivered') THEN 'ENTREGUE'
 WHEN EXISTS(SELECT 1 FROM whatsapp_eventos e WHERE e.phone_number_id=f.phone_number_id AND e.wamid=f.wamid AND e.tipo='status' AND e.estado='failed') THEN 'FALHOU'
 ELSE f.estado END,atualizado_em=now()
 WHERE f.phone_number_id=@phone AND f.wamid=@wamid AND f.estado IN ('ACEITO','ENTREGUE','LIDO','FALHOU','INCERTO')",db);
        cmd.Parameters.AddWithValue("phone",phone);cmd.Parameters.AddWithValue("wamid",wamid);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task OptOutMarketingAsync(string? phone,string? sender)
    {
        if(!WhatsAppSignupAssets.IdValido(phone))return;
        var normalized=WhatsAppTemplateDispatch.NormalizePhone(sender);
        if(normalized==null)return;
        await using var db=Connection();await db.OpenAsync();
        await using(var check=new NpgsqlCommand("SELECT to_regclass('public.whatsapp_consentimentos') IS NOT NULL AND to_regclass('public.whatsapp_fila') IS NOT NULL",db))
            if(!Convert.ToBoolean(await check.ExecuteScalarAsync()))return;
        await using var tx=await db.BeginTransactionAsync();
        await using(var cmd=new NpgsqlCommand(@"
 UPDATE whatsapp_consentimentos k SET autorizado=false,origem='WHATSAPP_SAIR',atualizado_em=now()
 FROM whatsapp_conexoes w, usuarios u
 WHERE w.phone_number_id=@phone AND w.usuario_id=k.usuario_id AND u.id_usuario=k.cliente_usuario_id
 AND k.categoria='MARKETING' AND regexp_replace(coalesce(u.telefone_usuario,''),'[^0-9]','','g') IN (@sender,substring(@sender from 3))",db,tx))
        {
            cmd.Parameters.AddWithValue("phone",phone!);cmd.Parameters.AddWithValue("sender",normalized);
            await cmd.ExecuteNonQueryAsync();
        }
        await using(var cmd=new NpgsqlCommand(@"
 UPDATE whatsapp_fila f SET estado='CANCELADO',atualizado_em=now()
 FROM whatsapp_conexoes w, usuarios u
 WHERE w.phone_number_id=@phone AND w.usuario_id=f.usuario_id AND u.id_usuario=f.cliente_usuario_id
 AND f.evento='RECUPERACAO' AND f.estado='PREPARADO'
 AND regexp_replace(coalesce(u.telefone_usuario,''),'[^0-9]','','g') IN (@sender,substring(@sender from 3))",db,tx))
        {
            cmd.Parameters.AddWithValue("phone",phone!);cmd.Parameters.AddWithValue("sender",normalized);
            await cmd.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
    }
}
