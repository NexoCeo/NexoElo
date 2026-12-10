using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Npgsql;
using SaaS.Domain.Models;
using SaaS.Infrastructure.Security;

namespace SaaS.Api.Services;

// Credencial exclusivamente institucional; jamais utiliza tokens de estabelecimentos.
public sealed class WhatsAppRecoveryService(IConfiguration config, IHttpClientFactory http,
    ILogger<WhatsAppRecoveryService> logger, IPasswordHasher<UsuarioModel> passwordHasher)
{
    private string? Setting(string name) => config["WhatsAppInstitucional:" + name];
    private string Graph => config["WhatsApp:GraphVersion"] ?? "v23.0";
    private static bool IdValido(string? value) => !string.IsNullOrWhiteSpace(value) && value.All(char.IsAsciiDigit);
    public bool Disponivel => config.GetValue<bool>("WhatsAppInstitucional:Enabled")
        && IdValido(Setting("PhoneNumberId")) && IdValido(Setting("WabaId"))
        && !string.IsNullOrWhiteSpace(Setting("AccessToken"))
        && !string.IsNullOrWhiteSpace(Setting("TemplateRecuperacaoSenha"));

    public static string? NormalizarTelefone(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 32 ||
            value.Any(c => !char.IsAsciiDigit(c) && c is not ('+' or '(' or ')' or '-' or ' '))) return null;
        var digits = new string(value.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length == 13 && digits.StartsWith("55", StringComparison.Ordinal)) digits = digits[2..];
        if (digits.Length != 11 || digits[0] == '0' || digits[1] == '0' || digits[2] != '9') return null;
        return "55" + digits;
    }

    public static object Payload(string telefone, string codigo, string template) => new
    {
        messaging_product = "whatsapp", recipient_type = "individual", to = telefone, type = "template",
        template = new
        {
            name = template, language = new { code = "pt_BR" },
            components = new object[]
            {
                new { type = "body", parameters = new[] { new { type = "text", text = codigo } } },
                new { type = "button", sub_type = "url", index = "0", parameters = new[] { new { type = "text", text = codigo } } }
            }
        }
    };

    public async Task<bool> EnviarAsync(string telefone, string codigo, int usuarioId)
    {
        if (!Disponivel) return false;
        try
        {
            var client = http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(12);
            using var request = new HttpRequestMessage(HttpMethod.Post,
                $"https://graph.facebook.com/{Graph}/{Setting("PhoneNumberId")}/messages");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Setting("AccessToken"));
            request.Content = JsonContent.Create(Payload(telefone, codigo, Setting("TemplateRecuperacaoSenha")!));
            using var response = await client.SendAsync(request);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (response.IsSuccessStatusCode && body.RootElement.TryGetProperty("messages", out var messages)
                && messages.ValueKind == JsonValueKind.Array && messages.GetArrayLength() > 0
                && messages[0].TryGetProperty("id", out var messageId) && !string.IsNullOrWhiteSpace(messageId.GetString()))
                return true;

            int? code = null, subcode = null;
            if (body.RootElement.TryGetProperty("error", out var error))
            {
                if (error.TryGetProperty("code", out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v)) code = v;
                if (error.TryGetProperty("error_subcode", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var sv)) subcode = sv;
            }
            logger.LogWarning("WhatsApp institucional recusado. Usuario {UsuarioId}, HTTP {Http}, codigo Meta {Code}, subcodigo {Subcode}.",
                usuarioId, (int)response.StatusCode, code, subcode);
        }
        catch (Exception ex)
        {
            // Nao registrar payload, telefone, OTP, token, nem resposta bruta da Meta.
            logger.LogWarning("Falha no WhatsApp institucional para usuario {UsuarioId}: {Tipo}.", usuarioId, ex.GetType().Name);
        }
        return false;
    }

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var db = new NpgsqlConnection(config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync();
        return db;
    }
    private string Hash(int id, string telefone, string codigo)
    {
        var pepper = config["PasswordRecovery:Pepper"] ?? "";
        if (Encoding.UTF8.GetByteCount(pepper) < 32) throw new InvalidOperationException("PasswordRecovery:Pepper invalido.");
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(pepper),
            Encoding.UTF8.GetBytes($"confirmar-telefone:{id}:{telefone}:{codigo}")));
    }

    public async Task<int?> LocalizarConfirmadoAsync(string telefone)
    {
        await using var db = await OpenAsync();
        await using var cmd = new NpgsqlCommand(@"SELECT v.usuario_id FROM whatsapp_recuperacao_telefone v
            JOIN usuarios u ON u.id_usuario=v.usuario_id
            WHERE v.telefone=@phone AND v.confirmado_em IS NOT NULL AND u.telefone_usuario=v.telefone_cadastro", db);
        cmd.Parameters.AddWithValue("phone", telefone);
        return await cmd.ExecuteScalarAsync() is int id ? id : null;
    }

    private static async Task<bool> LimitarAsync(NpgsqlConnection db, NpgsqlTransaction tx, int id, string finalidade)
    {
        await using var cmd = new NpgsqlCommand(@"INSERT INTO whatsapp_recuperacao_envios(usuario_id,finalidade,janela_inicio,quantidade,ultimo_envio)
            VALUES(@id,@tipo,NOW(),1,NOW())
            ON CONFLICT(usuario_id,finalidade) DO UPDATE SET
              quantidade=CASE WHEN whatsapp_recuperacao_envios.janela_inicio <= NOW()-INTERVAL '10 minutes' THEN 1 ELSE whatsapp_recuperacao_envios.quantidade+1 END,
              janela_inicio=CASE WHEN whatsapp_recuperacao_envios.janela_inicio <= NOW()-INTERVAL '10 minutes' THEN NOW() ELSE whatsapp_recuperacao_envios.janela_inicio END,
              ultimo_envio=NOW()
            WHERE whatsapp_recuperacao_envios.ultimo_envio <= NOW()-INTERVAL '60 seconds'
              AND (whatsapp_recuperacao_envios.quantidade < 3 OR whatsapp_recuperacao_envios.janela_inicio <= NOW()-INTERVAL '10 minutes')
            RETURNING quantidade", db, tx);
        cmd.Parameters.AddWithValue("id", id); cmd.Parameters.AddWithValue("tipo", finalidade);
        return await cmd.ExecuteScalarAsync() != null;
    }

    public async Task<bool> ReservarRecuperacaoAsync(int id, string telefone, string hash)
    {
        await using var db = await OpenAsync();
        await using var tx = await db.BeginTransactionAsync();
        await using var verificar = new NpgsqlCommand(@"SELECT u.id_usuario FROM usuarios u
            JOIN whatsapp_recuperacao_telefone v ON v.usuario_id=u.id_usuario
            WHERE u.id_usuario=@id AND v.telefone=@phone AND v.confirmado_em IS NOT NULL
              AND u.telefone_usuario=v.telefone_cadastro FOR UPDATE OF u", db, tx);
        verificar.Parameters.AddWithValue("id", id); verificar.Parameters.AddWithValue("phone", telefone);
        if (await verificar.ExecuteScalarAsync() == null || !await LimitarAsync(db,tx,id,"RECUPERACAO")) return false;
        await using var invalidar = new NpgsqlCommand("UPDATE recuperacao_senha SET usado=TRUE WHERE usuario_fk=@id AND usado=FALSE",db,tx);
        invalidar.Parameters.AddWithValue("id",id); await invalidar.ExecuteNonQueryAsync();
        await using var salvar = new NpgsqlCommand(@"INSERT INTO recuperacao_senha(usuario_fk,codigo,codigo_hash,data_expiracao,tentativas,codigo_validado,usado)
            VALUES(@id,'PROTEGIDO',@hash,CURRENT_TIMESTAMP+INTERVAL '10 minutes',0,FALSE,FALSE)",db,tx);
        salvar.Parameters.AddWithValue("id",id); salvar.Parameters.AddWithValue("hash",hash);
        await salvar.ExecuteNonQueryAsync(); await tx.CommitAsync(); return true;
    }

    public async Task InvalidarRecuperacaoAsync(int id, string hash)
    {
        await using var db = await OpenAsync();
        await using var cmd = new NpgsqlCommand("UPDATE recuperacao_senha SET usado=TRUE WHERE usuario_fk=@id AND codigo_hash=@hash AND usado=FALSE",db);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("hash",hash);await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(bool TemTelefone, bool Confirmado)> StatusAsync(int id)
    {
        await using var db=await OpenAsync();
        await using var cmd=new NpgsqlCommand(@"SELECT u.telefone_usuario, EXISTS(SELECT 1 FROM whatsapp_recuperacao_telefone v
            WHERE v.usuario_id=u.id_usuario AND v.telefone_cadastro=u.telefone_usuario AND v.confirmado_em IS NOT NULL)
            FROM usuarios u WHERE u.id_usuario=@id",db);
        cmd.Parameters.AddWithValue("id",id);
        await using var rd=await cmd.ExecuteReaderAsync();
        return await rd.ReadAsync() ? ( !rd.IsDBNull(0) && NormalizarTelefone(rd.GetString(0))!=null, rd.GetBoolean(1)) : (false,false);
    }

    public async Task<string> IniciarConfirmacaoAsync(int id, string senha)
    {
        if (!Disponivel) return "INDISPONIVEL";
        if (string.IsNullOrEmpty(senha) || senha.Length>512) return "SENHA_INVALIDA";
        string telefone, hash;
        var codigo=RandomNumberGenerator.GetInt32(0,1_000_000).ToString("D6");
        await using(var db=await OpenAsync())
        await using(var tx=await db.BeginTransactionAsync())
        {
            string? raw, senhaHash;
            await using(var cmd=new NpgsqlCommand("SELECT telefone_usuario,senha_usuario FROM usuarios WHERE id_usuario=@id FOR UPDATE",db,tx))
            {
                cmd.Parameters.AddWithValue("id",id);
                await using var rd=await cmd.ExecuteReaderAsync();
                if(!await rd.ReadAsync()) return "SENHA_INVALIDA";
                raw=rd.IsDBNull(0)?null:rd.GetString(0); senhaHash=rd.IsDBNull(1)?null:rd.GetString(1);
            }
            if (senhaHash==null || (passwordHasher.VerifyHashedPassword(new UsuarioModel {Id=id},senhaHash,senha)==PasswordVerificationResult.Failed
                && !LegacyPasswordHasher.VerificarSenha(senha,senhaHash))) return "SENHA_INVALIDA";
            var normalizado=NormalizarTelefone(raw);
            if(normalizado==null) return "TELEFONE_INVALIDO";
            telefone=normalizado; hash=Hash(id,telefone,codigo);
            if(!await LimitarAsync(db,tx,id,"CONFIRMACAO")) return "LIMITE";
            await using var salvar=new NpgsqlCommand(@"INSERT INTO whatsapp_recuperacao_telefone(usuario_id,telefone,telefone_cadastro,codigo_hash,expira_em,tentativas)
                VALUES(@id,@phone,@raw,@hash,NOW()+INTERVAL '10 minutes',0)
                ON CONFLICT(usuario_id) DO UPDATE SET telefone=EXCLUDED.telefone,telefone_cadastro=EXCLUDED.telefone_cadastro,
                codigo_hash=EXCLUDED.codigo_hash,expira_em=EXCLUDED.expira_em,tentativas=0,confirmado_em=NULL",db,tx);
            salvar.Parameters.AddWithValue("id",id);salvar.Parameters.AddWithValue("phone",telefone);salvar.Parameters.AddWithValue("raw",raw!);salvar.Parameters.AddWithValue("hash",hash);
            await salvar.ExecuteNonQueryAsync();await tx.CommitAsync();
        }
        if(await EnviarAsync(telefone,codigo,id)) return "ENVIADO";
        await using var cleanup=await OpenAsync();
        await using var invalidar=new NpgsqlCommand("DELETE FROM whatsapp_recuperacao_telefone WHERE usuario_id=@id AND codigo_hash=@hash AND confirmado_em IS NULL",cleanup);
        invalidar.Parameters.AddWithValue("id",id);invalidar.Parameters.AddWithValue("hash",hash);await invalidar.ExecuteNonQueryAsync();
        return "FALHA_ENVIO";
    }

    public async Task<bool> ConfirmarAsync(int id, string codigo)
    {
        if (!Disponivel || codigo.Length!=6 || !codigo.All(char.IsAsciiDigit)) return false;
        await using var db=await OpenAsync();await using var tx=await db.BeginTransactionAsync();
        string telefone;
        await using(var cmd=new NpgsqlCommand(@"SELECT v.telefone FROM whatsapp_recuperacao_telefone v JOIN usuarios u ON u.id_usuario=v.usuario_id
            WHERE v.usuario_id=@id AND v.telefone_cadastro=u.telefone_usuario AND v.confirmado_em IS NULL
              AND v.expira_em>NOW() AND v.tentativas<5 FOR UPDATE OF u,v",db,tx))
        {
            cmd.Parameters.AddWithValue("id",id);
            if(await cmd.ExecuteScalarAsync() is not string valor) return false;
            telefone=valor;
        }
        await using var update=new NpgsqlCommand(@"UPDATE whatsapp_recuperacao_telefone SET tentativas=tentativas+1,
            confirmado_em=CASE WHEN codigo_hash=@hash THEN NOW() ELSE NULL END,
            codigo_hash=CASE WHEN codigo_hash=@hash THEN NULL ELSE codigo_hash END
            WHERE usuario_id=@id RETURNING confirmado_em IS NOT NULL",db,tx);
        update.Parameters.AddWithValue("id",id);update.Parameters.AddWithValue("hash",Hash(id,telefone,codigo));
        try
        {
            var ok=await update.ExecuteScalarAsync() is true;
            await tx.CommitAsync();return ok;
        }
        catch(PostgresException ex) when(ex.SqlState=="23505"){return false;}
    }
}
