using System.Text.Json;
namespace SaaS.Api.Services;

// Return only operational flags and counts; never send raw identity data, descriptions or KYC payloads.
public sealed record StripeConnectSituacao(string Estado,bool CartaoAtivo,bool PixAtivo,bool RepassesAtivos,int PendenciasTitular,int EmVerificacao,bool RequisitosConsultados, string PixEstado = "CONSULTA_INDISPONIVEL")
{
    public static StripeConnectSituacao Indisponivel(string estado)=>new(estado,false,false,false,0,0,false);
    private static JsonElement Campo(JsonElement obj,string nome)=>obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty(nome,out var value)?value:default;
    private static string? Texto(JsonElement obj,string nome)=>Campo(obj,nome) is var value&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    private static bool Ativa(JsonElement cap)=>Texto(cap,"status")=="active";
    private static IEnumerable<JsonElement> Itens(JsonElement arr)=>arr.ValueKind==JsonValueKind.Array?arr.EnumerateArray().ToArray():Array.Empty<JsonElement>();
    public StripeConnectSituacao ComPix(string estado)
    {
        var ativo=estado=="ATIVO";
        return this with { PixAtivo=ativo, PixEstado=estado,
            Estado=ativo&&RepassesAtivos&&Estado=="PENDENTE"?"HABILITADA":Estado };
    }
    public static StripeConnectSituacao Ler(JsonElement conta)
    {
        if(Campo(conta,"closed").ValueKind==JsonValueKind.True)return Indisponivel("RESTRITA");
        var caps=Campo(Campo(Campo(conta,"configuration"),"merchant"),"capabilities");
        if(caps.ValueKind!=JsonValueKind.Object)return Indisponivel("CONSULTA_INDISPONIVEL");
        var card=Campo(caps,"card_payments");
        var payout=Campo(Campo(caps,"stripe_balance"),"payouts");
        var cartao=Ativa(card);var repasses=Ativa(payout);
        var req=Campo(conta,"requirements");var entries=Campo(req,"entries");
        var consultados=req.ValueKind==JsonValueKind.Object&&entries.ValueKind==JsonValueKind.Array;
        var titular=0;var analise=0;
        foreach(var entry in Itens(entries)){
            var actor=Texto(entry,"awaiting_action_from");
            if(actor=="user")titular++;
            else if(actor=="stripe")analise++;
        }
        var detalhes=new[]{card,payout}.SelectMany(cap=>Itens(Campo(cap,"status_details"))).Select(item=>Texto(item,"code")).ToArray();
        var restrita=detalhes.Any(code=>code is "rejected" or "listed" or "platform_paused" || code?.StartsWith("rejected_")==true);
        var estado=restrita?"RESTRITA":titular>0?"ACAO_NECESSARIA":analise>0?"EM_ANALISE":
            repasses&&cartao?"HABILITADA":
            new[]{card,payout}.Any(cap=>Texto(cap,"status")=="pending")?"EM_ANALISE":"PENDENTE";
        return new(estado,cartao,false,repasses,titular,analise,consultados);
    }
}
