using System.Text.Json;
namespace SaaS.Api.Services;

// Compatibilidade da API v1 com o ID da conta merchant criada em Accounts v2.
public static class StripePixCapability
{
    public static string Ler(JsonElement cap,string conta)
    {
        if(cap.ValueKind!=JsonValueKind.Object||!cap.TryGetProperty("id",out var id)||id.GetString()!="pix_payments"||
            !cap.TryGetProperty("account",out var acc)||acc.GetString()!=conta)return "CONSULTA_INDISPONIVEL";
        var status=cap.TryGetProperty("status",out var s)&&s.ValueKind==JsonValueKind.String?s.GetString():null;
        if(status=="active")return "ATIVO";
        if(status=="pending")return "EM_ANALISE";
        if(status=="unrequested"||cap.TryGetProperty("requested",out var req)&&req.ValueKind==JsonValueKind.False)return "NAO_SOLICITADO";
        if(status=="inactive")return "ACAO_NECESSARIA";
        return "CONSULTA_INDISPONIVEL";
    }
    public static async Task<string> Executar(HttpClient client,string conta,bool solicitar,ILogger logger)
    {
        var path="https://api.stripe.com/v1/accounts/"+Uri.EscapeDataString(conta)+"/capabilities/pix_payments";
        using var get=await client.GetAsync(path);
        if(!get.IsSuccessStatusCode)
        {
            var erro=await StripeConnectConsultaException.Criar(get);
            logger.LogWarning("Consulta capability Pix HTTP {Status}, código {Codigo}, request {RequestId}",erro.Status,erro.Codigo,erro.RequestId);
            if(solicitar)throw erro;
            return "CONSULTA_INDISPONIVEL";
        }
        using var original=JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var estado=Ler(original.RootElement,conta);
        // Já solicitada ou ativa: não repetir alterações.
        if(!solicitar||estado!="NAO_SOLICITADO")return estado;
        using var post=await client.PostAsync(path,new FormUrlEncodedContent(new Dictionary<string,string>{{"requested","true"}}));
        if(!post.IsSuccessStatusCode)throw await StripeConnectConsultaException.Criar(post);
        using var result=JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        return Ler(result.RootElement,conta);
    }
}
