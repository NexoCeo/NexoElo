using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaaS.Api.Services;

public sealed class AsaasFalha(int status) : Exception("Asaas HTTP "+status)
{ public int Status { get; }=status; }

public sealed class AsaasAgendamentos(IConfiguration config)
{
    private static readonly HttpClient Http=new(new HttpClientHandler {AllowAutoRedirect=false}) {Timeout=TimeSpan.FromSeconds(30)};
    private string Required(string key)=>!string.IsNullOrWhiteSpace(config["Asaas:"+key])?config["Asaas:"+key]!:throw new InvalidOperationException("Configuração Asaas ausente: "+key);
    public string Ambiente => (config["Asaas:Ambiente"]??"sandbox").Trim().ToLowerInvariant() switch
    { "sandbox"=>"sandbox","producao"=>"producao",_=>throw new InvalidOperationException("Ambiente Asaas inválido.") };
    public bool Habilitado => !string.IsNullOrWhiteSpace(config["Asaas:ApiKey"]);
    public string ChavePai=>Required("ApiKey");
    public string EmailWebhook=>Required("WebhookEmail");
    public string WebhookBase
    {
        get
        {
            var value=Required("WebhookBaseUrl");
            if(!Uri.TryCreate(value,UriKind.Absolute,out var uri)||uri.Scheme!="https"||uri.AbsolutePath!="/"||uri.Query!=""||uri.Fragment!="")
                throw new InvalidOperationException("WebhookBaseUrl deve ser a origem HTTPS da API.");
            return value;
        }
    }
    public async Task<JsonElement> Chamar(HttpMethod method,string path,string key,object? body=null)
    {
        var host=Ambiente=="sandbox"?"https://api-sandbox.asaas.com/v3/":"https://api.asaas.com/v3/";
        using var request=new HttpRequestMessage(method,host+path);
        request.Headers.Add("access_token",key);request.Headers.UserAgent.ParseAdd("NexoElo/1.0");
        if(body!=null) request.Content=JsonContent.Create(body);
        using var response=await Http.SendAsync(request);
        if(!response.IsSuccessStatusCode) throw new AsaasFalha((int)response.StatusCode);
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }
    private byte[] Key()
    {
        var key=Convert.FromBase64String(Required("EncryptionKey"));
        if(key.Length!=32) throw new InvalidOperationException("Asaas EncryptionKey deve ter 32 bytes em Base64.");
        return key;
    }
    public void ValidarCriptografia()=>_ = Key();
    private byte[] Aad(int id,string? finalidade=null)=>Encoding.UTF8.GetBytes("nexoelo-asaas:"+Ambiente+":"+id+(finalidade is null?"":":"+finalidade));
    public string Cifrar(string value,int id,string? finalidade=null)
    {
        var nonce=RandomNumberGenerator.GetBytes(12);var tag=new byte[16];var plain=Encoding.UTF8.GetBytes(value);var cipher=new byte[plain.Length];
        using var aes=new AesGcm(Key(),16);aes.Encrypt(nonce,plain,cipher,tag,Aad(id,finalidade));
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }
    public string Decifrar(string value,int id,string? finalidade=null)
    {
        var bytes=Convert.FromBase64String(value);
        if(bytes.Length<29) throw new CryptographicException("Credencial Asaas inválida.");
        var plain=new byte[bytes.Length-28];
        using var aes=new AesGcm(Key(),16);aes.Decrypt(bytes.AsSpan(0,12),bytes.AsSpan(28),bytes.AsSpan(12,16),plain,Aad(id,finalidade));
        return Encoding.UTF8.GetString(plain);
    }
    public string TokenWebhook(int id)
    {
        var secret=Required("WebhookSecret");if(secret.Length<32) throw new InvalidOperationException("Asaas WebhookSecret deve ter pelo menos 32 caracteres.");
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),Aad(id))).ToLowerInvariant();
    }
    public bool ValidarToken(int id,string token)=>id>0&&token.Length==64&&CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(TokenWebhook(id)),Encoding.UTF8.GetBytes(token));
    public string LinkCheckout(string id)=>(Ambiente=="sandbox"?"https://sandbox.asaas.com":"https://asaas.com")+"/checkoutSession/show?id="+Uri.EscapeDataString(id);
    public static string? Texto(JsonElement item,string campo)=>item.ValueKind==JsonValueKind.Object&&item.TryGetProperty(campo,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    public static string Digitos(string? s)=>new((s??"").Where(char.IsAsciiDigit).ToArray());
    public static bool UrlSegura(string? url)=>Uri.TryCreate(url,UriKind.Absolute,out var uri)&&uri.Scheme=="https"&&(uri.Host=="asaas.com"||uri.Host.EndsWith(".asaas.com",StringComparison.OrdinalIgnoreCase));
    public static long? TotalCheckout(JsonElement checkout)
    {
        if(!checkout.TryGetProperty("items",out var items)||items.ValueKind!=JsonValueKind.Array)return null;
        decimal total=0;
        foreach(var item in items.EnumerateArray())
        {
            if(!item.TryGetProperty("value",out var v)||!v.TryGetDecimal(out var valor)||valor<0||
                !item.TryGetProperty("quantity",out var q)||!q.TryGetInt32(out var qtd)||qtd<=0)return null;
            total+=valor*qtd;
        }
        return total>0?checked((long)decimal.Round(total*100,0,MidpointRounding.AwayFromZero)):null;
    }
}
