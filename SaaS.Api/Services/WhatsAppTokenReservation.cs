using Npgsql;
using SaaS.Domain.Rules;

namespace SaaS.Api.Services;

// Infraestrutura interna para o futuro worker. Não exposta por endpoint.
public sealed class WhatsAppTokenReservation
{
    private readonly IConfiguration _config;
    private readonly PlanoAcessoService _planos;
    public WhatsAppTokenReservation(IConfiguration config,PlanoAcessoService planos)
    { _config=config; _planos=planos; }

    public async Task<bool> ReserveAsync(int ownerId,string eventId,bool marketing,CancellationToken ct)
    {
        if(ownerId<=0 || string.IsNullOrWhiteSpace(eventId)||eventId.Length>200)return false;
        // Bloqueado por padrão, independentemente da configuração do modo de teste.
        if(!_config.GetValue<bool>("WhatsApp:CommercialSendingEnabled"))return false;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        // Todas as futuras reservas devem passar pelo mesmo bloqueio do titular.
        await using(var cmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8749,@id)",db,tx))
        {
            cmd.Parameters.AddWithValue("id",ownerId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        var plano=await _planos.ConsultarAsync(ownerId);
        var total=WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo);
        var teto=WhatsAppPlano.LimiteMarketing(plano.Plano,plano.AcessoAtivo);
        var mes=WhatsAppPlano.Competencia(DateTimeOffset.UtcNow);
        // A migration de categoria é obrigatória antes de qualquer reserva.
        long usados,usadosMarketing;
        await using(var cmd=new NpgsqlCommand(@"SELECT COALESCE(SUM(tokens),0)::bigint,
 COALESCE(SUM(tokens) FILTER(WHERE categoria='MARKETING'),0)::bigint
 FROM whatsapp_consumo_tokens WHERE usuario_id=@id AND competencia=@mes",db,tx))
        {
            cmd.Parameters.AddWithValue("id",ownerId);cmd.Parameters.AddWithValue("mes",mes);
            await using var rd=await cmd.ExecuteReaderAsync(ct);
            await rd.ReadAsync(ct);usados=rd.GetInt64(0);usadosMarketing=rd.GetInt64(1);
        }
        if(!WhatsAppPlano.PodeConsumir(total,teto,usados,usadosMarketing,marketing))return false;
        // Conservative internal cost ceiling; configured explicitly in BRL before activation.
        var utilityCost=_config.GetValue<decimal>("WhatsApp:UtilityCostCeilingBrl");
        var marketingCost=_config.GetValue<decimal>("WhatsApp:MarketingCostCeilingBrl");
        if(utilityCost<=0 || marketingCost<=0)return false;
        await using(var budget=new NpgsqlCommand("SELECT limite_mensal_reais FROM whatsapp_conexoes WHERE usuario_id=@id AND status='CONECTADO'",db,tx))
        {
            budget.Parameters.AddWithValue("id",ownerId);
            var value=await budget.ExecuteScalarAsync(ct);
            if(value is not decimal ceiling)return false;
            var projected=(usados-usadosMarketing)*utilityCost+((decimal)usadosMarketing/WhatsAppPlano.CustoMarketing)*marketingCost+(marketing?marketingCost:utilityCost);
            if(projected>ceiling)return false;
        }
        await using(var cmd=new NpgsqlCommand(@"INSERT INTO whatsapp_consumo_tokens(usuario_id,competencia,identificador,tokens,categoria)
 SELECT @id,@mes,@evento,@tokens,@categoria
 WHERE EXISTS(SELECT 1 FROM whatsapp_conexoes WHERE usuario_id=@id AND status='CONECTADO' AND (NOT @marketing OR promocoes))
 AND NOT EXISTS(SELECT 1 FROM whatsapp_consumo_tokens WHERE usuario_id=@id AND identificador=@evento)
 ON CONFLICT DO NOTHING",db,tx))
        {
            cmd.Parameters.AddWithValue("id",ownerId);cmd.Parameters.AddWithValue("mes",mes);
            cmd.Parameters.AddWithValue("evento",eventId);cmd.Parameters.AddWithValue("marketing",marketing);
            cmd.Parameters.AddWithValue("tokens",marketing?WhatsAppPlano.CustoMarketing:WhatsAppPlano.CustoUtilidade);
            cmd.Parameters.AddWithValue("categoria",marketing?"MARKETING":"UTILIDADE");
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)return false;
        }
        // A reserva só existe se a fila for atualizada na mesma transação.
        await using(var cmd=new NpgsqlCommand(@"UPDATE whatsapp_fila SET estado='RESERVADO',atualizado_em=now()
 WHERE usuario_id=@id AND identificador=@evento AND estado='PREPARADO'
 AND tokens=@tokens AND (evento='RECUPERACAO')=@marketing",db,tx))
        {
            cmd.Parameters.AddWithValue("id",ownerId);cmd.Parameters.AddWithValue("evento",eventId);
            cmd.Parameters.AddWithValue("tokens",marketing?WhatsAppPlano.CustoMarketing:WhatsAppPlano.CustoUtilidade);
            cmd.Parameters.AddWithValue("marketing",marketing);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)return false;
        }
        await tx.CommitAsync(ct);
        return true;
    }
}
