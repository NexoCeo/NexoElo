using System.Text.Json;
using System.Text.RegularExpressions;
namespace SaaS.Api.Services;

public sealed class StripeConnectConsultaException(int status,string codigo,string? requestId):Exception("Consulta de contas Stripe recusada.")
{
    public int Status {get;}=status;
    public string Codigo {get;}=codigo;
    public string? RequestId {get;}=requestId;
    public static async Task<StripeConnectConsultaException> Criar(HttpResponseMessage response)
    {
        var codigo="STRIPE_LISTAGEM_RECUSADA";
        try{
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var obj=json.RootElement;
            if(obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty("error",out var error))obj=error;
            if(obj.ValueKind==JsonValueKind.Object&&obj.TryGetProperty("code",out var code)&&code.ValueKind==JsonValueKind.String
                && code.GetString() is string valor && Regex.IsMatch(valor,@"\A[a-zA-Z0-9_]{1,100}\z"))
                codigo=valor;
        }catch(JsonException){}
        var req=response.Headers.TryGetValues("Request-Id",out var values)?values.FirstOrDefault():null;
        if(req is not null&&!Regex.IsMatch(req,@"\Areq_[a-zA-Z0-9]{1,100}\z"))req=null;
        return new((int)response.StatusCode,codigo,req);
    }
}
