using System.Net.Http.Headers;
using System.Text.Json;
using Npgsql;

namespace SaaS.Api.Services;

// Fila durável: o cancelamento autorizado grava ESTORNO_PENDENTE na mesma
// transação da reserva. Não estorna assinaturas nem pagamentos legados Asaas.
public sealed class StripeEstornosWorker(IConfiguration config, ILogger<StripeEstornosWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            do {
                try { await Processar(ct); await ConciliarPagamentos(ct); }
                catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
                catch(Exception ex){logger.LogWarning("Fila de estornos Stripe indisponível: {Tipo}",ex.GetType().Name);}
            }while(await timer.WaitForNextTickAsync(ct));
        }catch(OperationCanceledException) when(ct.IsCancellationRequested){}
    }
    private async Task Processar(CancellationToken ct)
    {
        var key=config["Stripe:SecretKey"];
        if(string.IsNullOrWhiteSpace(key))return;
        await using var conn=new NpgsqlConnection(config.GetConnectionString("DefaultConnection"));
        await conn.OpenAsync(ct);
        var ids=new List<int>();
        await using(var cmd=new NpgsqlCommand(@"SELECT p.agendamento_fk FROM pagamentos_agendamento_asaas p
            JOIN agendamentos a ON a.id_agendamento=p.agendamento_fk
            WHERE p.provedor='STRIPE' AND p.status='ESTORNO_PENDENTE' AND p.stripe_cancelamento_solicitado_em IS NOT NULL
            AND a.status_agendamento='CANCELADO' ORDER BY p.atualizado_em LIMIT 30",conn))
        await using(var rd=await cmd.ExecuteReaderAsync(ct))
            while(await rd.ReadAsync(ct))ids.Add(rd.GetInt32(0));
        foreach(var id in ids)
        {
            if(ct.IsCancellationRequested)break;
            try {await ProcessarUm(conn,key,id,ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Estorno Stripe do agendamento {Id} aguarda conciliação: {Tipo}",id,ex.GetType().Name);}
        }
    }
    // A confirmação também é recuperada pela API se o webhook atrasar ou falhar.
    private async Task ConciliarPagamentos(CancellationToken ct)
    {
        var key=config["Stripe:SecretKey"];
        if(string.IsNullOrWhiteSpace(key))return;
        await using var conn=new NpgsqlConnection(config.GetConnectionString("DefaultConnection"));
        await conn.OpenAsync(ct);
        var itens=new List<(int Id,string Conta,string Sessao,long Valor)>();
        await using(var cmd=new NpgsqlCommand(@"SELECT agendamento_fk,stripe_conta_id,stripe_session_id,valor_centavos
            FROM pagamentos_agendamento_asaas WHERE provedor='STRIPE' AND metodo='ONLINE' AND status='PENDENTE'
            AND stripe_conta_id IS NOT NULL AND stripe_session_id IS NOT NULL
            AND atualizado_em < NOW()-interval '30 seconds' ORDER BY atualizado_em LIMIT 30",conn))
        await using(var rd=await cmd.ExecuteReaderAsync(ct))
            while(await rd.ReadAsync(ct))itens.Add((rd.GetInt32(0),rd.GetString(1),rd.GetString(2),rd.GetInt64(3)));
        foreach(var item in itens)
        {
            if(ct.IsCancellationRequested)break;
            if(!item.Conta.StartsWith("acct_"))continue;
            var live=key.StartsWith("sk_live_")||key.StartsWith("rk_live_");
            if((live&&!item.Sessao.StartsWith("cs_live_"))||(!live&&!item.Sessao.StartsWith("cs_test_")))continue;
            try
            {
                using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(20)};
                http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",key);
                http.DefaultRequestHeaders.Add("Stripe-Account",item.Conta);
                var checkout=await Chamar(http,HttpMethod.Get,"checkout/sessions/"+Uri.EscapeDataString(item.Sessao),ct);
                if(Texto(checkout,"id")!=item.Sessao||Texto(checkout,"mode")!="payment"||
                    Texto(checkout,"client_reference_id")!=item.Id.ToString()||Texto(checkout,"currency")!="brl"||Numero(checkout,"amount_total")!=item.Valor)continue;
                var intent=Texto(checkout,"payment_intent");
                var pago=Texto(checkout,"payment_status")=="paid"&&!string.IsNullOrWhiteSpace(intent);
                var expirado=Texto(checkout,"status")=="expired"&&Texto(checkout,"payment_status")=="unpaid";
                await using var update=new NpgsqlCommand(@"UPDATE pagamentos_agendamento_asaas SET
                    status=CASE WHEN @pago THEN 'PAGO' WHEN @expirado THEN 'FALHOU' ELSE status END,
                    stripe_payment_intent_id=COALESCE(@intent,stripe_payment_intent_id),atualizado_em=NOW()
                    WHERE agendamento_fk=@id AND stripe_conta_id=@conta AND stripe_session_id=@sessao
                    AND valor_centavos=@valor AND provedor='STRIPE' AND status='PENDENTE'",conn);
                update.Parameters.AddWithValue("id",item.Id);update.Parameters.AddWithValue("conta",item.Conta);
                update.Parameters.AddWithValue("sessao",item.Sessao);update.Parameters.AddWithValue("valor",item.Valor);
                update.Parameters.AddWithValue("pago",pago);update.Parameters.AddWithValue("expirado",expirado);
                update.Parameters.Add("intent",NpgsqlTypes.NpgsqlDbType.Varchar).Value=(object?)intent??DBNull.Value;
                await update.ExecuteNonQueryAsync(ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Conciliação Stripe do agendamento {Id}: {Tipo}",item.Id,ex.GetType().Name);}
        }
    }
    private static string? Texto(JsonElement obj,string field)=>obj.TryGetProperty(field,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private static long Numero(JsonElement obj,string field)=>obj.TryGetProperty(field,out var v)&&v.TryGetInt64(out var n)?n:-1;
    private static async Task<JsonElement> Chamar(HttpClient http,HttpMethod method,string path,CancellationToken ct,Dictionary<string,string>? body=null,string? idem=null)
    {
        using var req=new HttpRequestMessage(method,"https://api.stripe.com/v1/"+path);
        if(body is not null)req.Content=new FormUrlEncodedContent(body);
        if(idem is not null)req.Headers.Add("Idempotency-Key",idem);
        using var res=await http.SendAsync(req,ct);
        res.EnsureSuccessStatusCode();
        using var doc=JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }
    private static async Task Estado(NpgsqlConnection conn,int id,string status,string? refund,CancellationToken ct)
    {
        await using var cmd=new NpgsqlCommand(@"UPDATE pagamentos_agendamento_asaas SET status=@s,
            stripe_refund_id=COALESCE(@refund,stripe_refund_id),atualizado_em=NOW()
            WHERE agendamento_fk=@id AND provedor='STRIPE' AND status='ESTORNO_PENDENTE'",conn);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("s",status);
        cmd.Parameters.Add("refund",NpgsqlTypes.NpgsqlDbType.Varchar).Value=(object?)refund??DBNull.Value;
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private async Task ProcessarUm(NpgsqlConnection conn,string key,int id,CancellationToken ct)
    {
        await using(var locker=new NpgsqlCommand("SELECT pg_try_advisory_lock(8741,@id)",conn))
        {locker.Parameters.AddWithValue("id",id);if(await locker.ExecuteScalarAsync(ct) is not true)return;}
        try
        {
            string? conta,session,pi;long valor;DateTime? tentativa;
            await using(var cmd=new NpgsqlCommand(@"SELECT p.stripe_conta_id,p.stripe_session_id,p.stripe_payment_intent_id,p.valor_centavos,p.stripe_refund_tentativa_em
                FROM pagamentos_agendamento_asaas p JOIN agendamentos a ON a.id_agendamento=p.agendamento_fk
                WHERE p.agendamento_fk=@id AND p.provedor='STRIPE' AND p.metodo='ONLINE' AND p.status='ESTORNO_PENDENTE'
                AND p.stripe_cancelamento_solicitado_em IS NOT NULL AND a.status_agendamento='CANCELADO'",conn))
            {
                cmd.Parameters.AddWithValue("id",id);
                await using var rd=await cmd.ExecuteReaderAsync(ct);
                if(!await rd.ReadAsync(ct))return;
                conta=rd.IsDBNull(0)?null:rd.GetString(0);session=rd.IsDBNull(1)?null:rd.GetString(1);
                pi=rd.IsDBNull(2)?null:rd.GetString(2);valor=rd.GetInt64(3);tentativa=rd.IsDBNull(4)?null:rd.GetDateTime(4);
            }
            await Estado(conn,id,"ESTORNO_PENDENTE",null,ct);
            if(string.IsNullOrWhiteSpace(conta)||!conta.StartsWith("acct_")||string.IsNullOrWhiteSpace(session)||!session.StartsWith("cs_"))
            {await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            // O modo da sessão não pode divergir da chave compartilhada.
            var live=key.StartsWith("sk_live_")||key.StartsWith("rk_live_");
            if((live&&!session.StartsWith("cs_live_"))||(!live&&!session.StartsWith("cs_test_")))return;
            using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(20)};
            http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",key);
            http.DefaultRequestHeaders.Add("Stripe-Account",conta);
            var checkout=await Chamar(http,HttpMethod.Get,"checkout/sessions/"+Uri.EscapeDataString(session),ct);
            if(Texto(checkout,"id")!=session||Texto(checkout,"mode")!="payment"||Texto(checkout,"client_reference_id")!=id.ToString()
                ||Texto(checkout,"currency")!="brl"||Numero(checkout,"amount_total")!=valor)
            {await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            if(Texto(checkout,"status")=="open")
                checkout=await Chamar(http,HttpMethod.Post,"checkout/sessions/"+Uri.EscapeDataString(session)+"/expire",ct,new());
            var intent=Texto(checkout,"payment_intent");
            if(pi is not null&&pi!=intent){await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            if(string.IsNullOrWhiteSpace(intent))
            {
                if(Texto(checkout,"status")=="expired"&&Texto(checkout,"payment_status")=="unpaid")
                    await Estado(conn,id,"CANCELADO",null,ct);
                return;
            }
            var payment=await Chamar(http,HttpMethod.Get,"payment_intents/"+Uri.EscapeDataString(intent),ct);
            var state=Texto(payment,"status");
            if(state!="succeeded")
            {
                if(state=="canceled"||(Texto(checkout,"status")=="expired"&&state=="requires_payment_method"))
                    await Estado(conn,id,"CANCELADO",null,ct);
                return; // Ainda em processamento: consultar novamente, sem afirmar estorno.
            }
            if(Texto(payment,"currency")!="brl"||Numero(payment,"amount_received")!=valor)
            {await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            // Concilia reembolsos existentes, inclusive os feitos no Dashboard, antes de criar outro.
            var lista=await Chamar(http,HttpMethod.Get,"refunds?payment_intent="+Uri.EscapeDataString(intent)+"&limit=100",ct);
            var refunds=lista.GetProperty("data").EnumerateArray().ToArray();
            var sucesso=refunds.Where(x=>Texto(x,"status")=="succeeded").Sum(x=>Numero(x,"amount"));
            if(sucesso==valor){await Estado(conn,id,"REEMBOLSADO",Texto(refunds.First(x=>Texto(x,"status")=="succeeded"),"id"),ct);return;}
            if(lista.TryGetProperty("has_more",out var more)&&more.ValueKind==JsonValueKind.True)
            {await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            if(refunds.Any(x=>Texto(x,"status") is "pending" or "requires_action"))return;
            // Reembolso parcial ou rejeitado exige revisão; não emitir nova operação automaticamente.
            if(refunds.Length>0||tentativa.HasValue&&DateTime.UtcNow-tentativa.Value>TimeSpan.FromHours(23))
            {await Estado(conn,id,"ESTORNO_FALHOU",null,ct);return;}
            // Reserva durável anterior à chamada externa; chave idempotente por PaymentIntent.
            await using(var cmd=new NpgsqlCommand(@"UPDATE pagamentos_agendamento_asaas
                SET stripe_refund_tentativa_em=COALESCE(stripe_refund_tentativa_em,NOW()),
                    stripe_payment_intent_id=@intent WHERE agendamento_fk=@id AND status='ESTORNO_PENDENTE'",conn))
            {cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("intent",intent);if(await cmd.ExecuteNonQueryAsync(ct)!=1)return;}
            var refund=await Chamar(http,HttpMethod.Post,"refunds",ct,new(){
                ["payment_intent"]=intent,["amount"]=valor.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["reason"]="requested_by_customer",["metadata[agendamento_id]"]=id.ToString()
            },"nexoelo-estorno-integral-"+intent);
            var status=Texto(refund,"status");
            await Estado(conn,id,status=="succeeded"&&Numero(refund,"amount")==valor?"REEMBOLSADO":
                status is "failed" or "canceled"?"ESTORNO_FALHOU":"ESTORNO_PENDENTE",Texto(refund,"id"),ct);
        }
        finally
        {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(8741,@id)",conn);
            unlock.Parameters.AddWithValue("id",id);await unlock.ExecuteScalarAsync();
        }
    }
}
