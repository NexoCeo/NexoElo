using System.Globalization;
using System.Text.Json;

namespace SaaS.Api.Services;

// Taxas vigentes da subconta, em centavos e pontos-base.
public sealed record AsaasTarifas(int CartaoBps,long CartaoFixa,long PixFixa,int PixBps,long PixMinima,long? PixMaxima)
{
    private static decimal? Numero(JsonElement obj,string campo) =>
        obj.ValueKind==JsonValueKind.Object && obj.TryGetProperty(campo,out var v) && v.ValueKind==JsonValueKind.Number && v.TryGetDecimal(out var n)?n:null;
    private static long Centavos(decimal n)
    {
        if(n<0 || n>1000000 || n*100!=decimal.Truncate(n*100))throw new InvalidOperationException("Tarifa Asaas inválida.");
        return checked((long)(n*100));
    }
    private static int Bps(decimal n)
    {
        var bps=Centavos(n);
        if(bps>=10000)throw new InvalidOperationException("Percentual Asaas inválido.");
        return (int)bps;
    }
    private static bool Promocao(JsonElement obj,string campo,DateTimeOffset agora) =>
        DateTimeOffset.TryParse(AsaasAgendamentos.Texto(obj,campo),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var expira)
        && expira>agora;
    public static AsaasTarifas Ler(JsonElement dados,DateTimeOffset agora)
    {
        var payment=dados.GetProperty("payment");
        var cartao=payment.GetProperty("creditCard");var pix=payment.GetProperty("pix");
        var percentual=Numero(cartao,"oneInstallmentPercentage")??throw new InvalidOperationException("Taxa de cartão ausente.");
        if(Promocao(cartao,"discountExpiration",agora))percentual=Numero(cartao,"discountOneInstallmentPercentage")??percentual;
        var fixa=Centavos(Numero(cartao,"operationValue")??throw new InvalidOperationException("Taxa operacional ausente."));
        var pixFixa=Numero(pix,"fixedFeeValue");var pixPercentual=Numero(pix,"percentageFee");
        if(pixFixa is null && pixPercentual is null)throw new InvalidOperationException("Taxa Pix ausente.");
        if(Promocao(pix,"discountExpiration",agora))pixFixa=Numero(pix,"fixedFeeValueWithDiscount")??pixFixa;
        var gratis=Numero(pix,"monthlyCreditsWithoutFee");var usados=Numero(pix,"creditsReceivedOfCurrentMonth");
        if(gratis.HasValue && usados.HasValue && gratis.Value>usados.Value)return new(Bps(percentual),fixa,0,0,0,null);
        if(pixFixa.GetValueOrDefault()>0 && pixPercentual.GetValueOrDefault()>0)
            throw new InvalidOperationException("Regra Pix combinada não reconhecida.");
        var pixBps=Bps(pixPercentual??0);var min=Centavos(Numero(pix,"minimumFeeValue")??0);
        var max=Numero(pix,"maximumFeeValue") is decimal teto?Centavos(teto):(long?)null;
        if(max.HasValue && max.Value<min)throw new InvalidOperationException("Limites Pix inválidos.");
        return new(Bps(percentual),fixa,Centavos(pixFixa??0),pixBps,min,max);
    }
    public (long Total,long Tarifa) Calcular(long valor,string meio)
    {
        if(meio=="CREDIT_CARD")return AsaasAgendamentos.CalcularTotal(valor,CartaoBps,CartaoFixa);
        if(meio!="PIX"||valor<=0)throw new ArgumentException("Valor ou meio inválido.");
        if(PixBps==0)return AsaasAgendamentos.CalcularTotal(valor,0,PixFixa);
        long Tarifa(long total)
        {
            var taxa=Math.Max(PixMinima,checked((long)decimal.Ceiling(total*PixBps/10000m)));
            return PixMaxima is long max?Math.Min(taxa,max):taxa;
        }
        var low=valor;
        var high=AsaasAgendamentos.CalcularTotal(valor,PixBps,PixMinima).Total;
        while(low<high)
        {
            var mid=low+(high-low)/2;
            if(mid-Tarifa(mid)>=valor)high=mid;else low=mid+1;
        }
        return (low,low-valor);
    }
    public static bool TransferenciaPixSemTarifa(JsonElement dados,DateTimeOffset agora)
    {
        var pix=dados.GetProperty("transfer").GetProperty("pix");
        var valor=Numero(pix,"feeValue");
        if(Promocao(pix,"expirationDate",agora))valor=Numero(pix,"discountValue")??valor;
        // Não presumir que ainda há franquia gratuita de transferências.
        return valor==0m;
    }
}
