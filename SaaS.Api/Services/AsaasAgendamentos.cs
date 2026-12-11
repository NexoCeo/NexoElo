using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SaaS.Api.Services;

public sealed class AsaasFalha(int status, string codigo="erro_http", string detalhe="O Asaas recusou a requisição.") : Exception("Asaas HTTP "+status+" ("+codigo+")")
{
    public int Status { get; }=status;
    public string Codigo { get; }=codigo;
    public string Detalhe { get; }=detalhe;

    // Nunca propagar o corpo bruto: pode conter CPF, e-mail, tokens e outros dados privados.
    public static AsaasFalha Interpretar(int status,string body)
    {
        var codigo="erro_http";
        var detalhe=status switch {
            401=>"A chave API da conta foi recusada pelo Asaas.",
            403=>"A chave API ou a conta não possui permissão para esta operação.",
            429=>"Limite de requisições do Asaas atingido.",
            >=500=>"Serviço Asaas temporariamente indisponível.",
            _=>"O Asaas recusou a requisição. Consulte os logs de requisições no painel Asaas."
        };
        try
        {
            using var doc=JsonDocument.Parse(body);
            if(doc.RootElement.ValueKind==JsonValueKind.Object && doc.RootElement.TryGetProperty("errors",out var erros) && erros.ValueKind==JsonValueKind.Array)
            {
                foreach(var item in erros.EnumerateArray())
                {
                    var raw=AsaasAgendamentos.Texto(item,"code");
                    // Códigos reconhecidos são seguros para registro; nunca registrar valores arbitrários.
                    if(raw is "invalid_object" or "invalid_action" or "invalid_access_token" or "unauthorized" or "forbidden" or "not_found" or "invalid_parameter" or "invalid_request" or "invalid_cpf_cnpj" or "invalid_email") codigo=raw;
                    var desc=(AsaasAgendamentos.Texto(item,"description")??"").ToLowerInvariant();
                    if(status is 400 or 422)
                    {
                        if((desc.Contains("email")||desc.Contains("e-mail")) && (desc.Contains("já está em uso")||desc.Contains("já cadastrado")||desc.Contains("já existe")))
                        { detalhe="Este e-mail já está cadastrado no Asaas. Informe outro e-mail."; break; }
                        if(desc.Contains("cpf")||desc.Contains("cnpj")) detalhe="O Asaas recusou o CPF/CNPJ informado. Confira o documento.";
                        else if(desc.Contains("email")||desc.Contains("e-mail")) detalhe="O Asaas recusou o e-mail informado.";
                        else if(desc.Contains("cep")||desc.Contains("endereço")||desc.Contains("postal")) detalhe="O Asaas recusou os dados de endereço.";
                        else if(desc.Contains("telefone")||desc.Contains("celular")) detalhe="O Asaas recusou o telefone informado.";
                        else if(desc.Contains("nome")) detalhe="O Asaas recusou o nome cadastral.";
                        else if(desc.Contains("faturamento")||desc.Contains("renda")) detalhe="O Asaas recusou a renda ou faturamento informado.";
                        else if(desc.Contains("webhook")) detalhe="O Asaas recusou a configuração do webhook.";
                        else if(desc.Contains("aprova")) detalhe="O Asaas recusou a operação de aprovação. Consulte a situação cadastral e os logs no Asaas.";
                    }
                }
            }
        }
        catch(JsonException) { }
        return new(status,codigo,detalhe);
    }
}

public sealed record SituacaoAsaas(string? General,string? CommercialInfo,string? BankAccountInfo,string? Documentation)
{
    public bool Aprovada=>General=="APPROVED";
    public static SituacaoAsaas Ler(JsonElement status)
    {
        static string? Campo(JsonElement item,string nome)
        {
            var v=AsaasAgendamentos.Texto(item,nome);
            return v is "APPROVED" or "PENDING" or "AWAITING_APPROVAL" or "REJECTED" or "EXPIRED" or "NOT_REQUIRED" or "NOT_APPROVED" ? v : v is null?null:"DESCONHECIDO";
        }
        return new(Campo(status,"general"),Campo(status,"commercialInfo"),Campo(status,"bankAccountInfo"),Campo(status,"documentation"));
    }
}

public sealed class AsaasAgendamentos(IConfiguration config)
{
    private static readonly HttpClient Http=new(new HttpClientHandler {AllowAutoRedirect=false}) {Timeout=TimeSpan.FromSeconds(30)};
    private string Required(string key)=>!string.IsNullOrWhiteSpace(config["Asaas:"+key])?config["Asaas:"+key]!:throw new InvalidOperationException("Configuração Asaas ausente: "+key);
    public string Ambiente => (config["Asaas:Ambiente"]??"sandbox").Trim().ToLowerInvariant() switch
    { "sandbox"=>"sandbox","producao"=>"producao",_=>throw new InvalidOperationException("Ambiente Asaas inválido.") };
    public bool SimulacaoSandbox => string.Equals(config["Asaas:Ambiente"]?.Trim(),"sandbox",StringComparison.OrdinalIgnoreCase);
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
        if(path=="sandbox/myAccount/approve" && !SimulacaoSandbox) throw new InvalidOperationException("Aprovação simulada permitida somente no Sandbox explicitamente configurado.");
        var host=Ambiente=="sandbox"?"https://api-sandbox.asaas.com/v3/":"https://api.asaas.com/v3/";
        using var request=new HttpRequestMessage(method,host+path);
        request.Headers.Add("access_token",key);request.Headers.UserAgent.ParseAdd("NexoElo/1.0");
        if(body is HttpContent content) request.Content=content;
        else if(body!=null) request.Content=JsonContent.Create(body);
        using var response=await Http.SendAsync(request);
        var conteudo=await response.Content.ReadAsStringAsync();
        if(!response.IsSuccessStatusCode) throw AsaasFalha.Interpretar((int)response.StatusCode,conteudo);
        if(path=="sandbox/myAccount/approve") return default; // A confirmação vem exclusivamente do GET de status.
        using var doc=JsonDocument.Parse(conteudo);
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
    public static (long Total,long Tarifa) CalcularTotal(long valor,int bps,long fixa)
    {
        if(valor<=0 || bps<0 || bps>=10000 || fixa<0) throw new ArgumentException("Tarifa ou valor inválido.");
        var total=checked((long)decimal.Ceiling((valor+(decimal)fixa)*10000m/(10000-bps)));
        return (total,total-valor);
    }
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
