using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using SaaS.Domain.Rules;

namespace SaaS.Api.Services;

// The caller must hold a durable reservation before invoking SendAsync.
// Never retry an ambiguous POST: a timeout does not prove that Meta rejected it.
public sealed class WhatsAppTemplateDispatch
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _config;
    public WhatsAppTemplateDispatch(IHttpClientFactory http,IConfiguration config){_http=http;_config=config;}
    public sealed record Result(string State,string? Wamid);
    public static string? NormalizePhone(string? raw)
    {
        var digits=Regex.Replace(raw??"","[^0-9]","");
        if(Regex.IsMatch(digits,@"^[1-9][0-9]9[0-9]{8}$"))digits="55"+digits;
        return Regex.IsMatch(digits,@"^55[1-9][0-9]9[0-9]{8}$")?digits:null;
    }
    // Normalize imported uppercase/lowercase display names, preserving deliberately mixed-case brands.
    public static string FormatDisplayName(string value)
    {
        var culture=CultureInfo.GetCultureInfo("pt-BR");
        var first=true;
        return Regex.Replace(value,@"[\p{L}\p{M}]+",match=>
        {
            var word=match.Value;
            var lower=word.ToLower(culture);
            var isFirst=first;
            first=false;
            if(!isFirst && lower is ("da" or "das" or "de" or "do" or "dos" or "e"))return lower;
            if(word==lower||word==word.ToUpper(culture))return culture.TextInfo.ToTitleCase(lower);
            return word;
        });
    }

    public static string[] Parameters(string key,string customer,string establishment,string? service,DateTime? bookingDate)
    {
        string Clean(string? value)
        {
            var s=Regex.Replace(value??"",@"\s+"," ").Trim();
            if(s.Length==0||s.Length>200)throw new ArgumentException("Invalid template parameter");
            return s;
        }
        var customerName=FormatDisplayName(Clean(customer));
        var businessName=FormatDisplayName(Clean(establishment));
        if(key=="recuperacao")return new[]{customerName,businessName};
        if(bookingDate==null)throw new ArgumentException("Missing booking date");
        // data_agendamento is a timestamp without time zone, stored in Sao Paulo local time.
        var local=bookingDate.Value;
        return new[]{customerName,Clean(service),businessName,local.ToString("dd/MM/yyyy",CultureInfo.InvariantCulture),local.ToString("HH:mm",CultureInfo.InvariantCulture)};
    }
    private string Version=>_config["WhatsApp:GraphVersion"]??"v25.0";
    private HttpRequestMessage Request(HttpMethod method,string path,string token)
    {
        if(!Regex.IsMatch(Version,@"^v[0-9]+\.[0-9]+$"))throw new InvalidOperationException("Invalid Graph version");
        var req=new HttpRequestMessage(method,$"https://graph.facebook.com/{Version}/{path}");
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        return req;
    }
    private static string? Field(JsonElement e,string key)=>e.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    public async Task<bool> ApprovedAsync(string waba,string phone,string token,WhatsAppTemplateCatalog.Model model,CancellationToken ct)
    {
        if(!WhatsAppSignupAssets.IdValido(waba)||!WhatsAppSignupAssets.IdValido(phone))return false;
        using var client=_http.CreateClient();
        using var ownership=Request(HttpMethod.Get,waba+"/phone_numbers?fields=id&limit=100",token);
        using var ownResponse=await client.SendAsync(ownership,ct);
        if(!ownResponse.IsSuccessStatusCode)return false;
        using var own=JsonDocument.Parse(await ownResponse.Content.ReadAsStringAsync(ct));
        if(!own.RootElement.TryGetProperty("data",out var phones)||!phones.EnumerateArray().Any(p=>Field(p,"id")==phone))return false;
        using var req=Request(HttpMethod.Get,waba+"/message_templates?fields=name,language,status,category,components&limit=100&name="+Uri.EscapeDataString(model.Name),token);
        using var response=await client.SendAsync(req,ct);
        if(!response.IsSuccessStatusCode)return false;
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!json.RootElement.TryGetProperty("data",out var data))return false;
        return IsApproved(data,model);
    }
    public static bool IsApproved(JsonElement data,WhatsAppTemplateCatalog.Model model)
    {
        return data.ValueKind==JsonValueKind.Array && data.EnumerateArray().Any(m=>m.ValueKind==JsonValueKind.Object &&
            Field(m,"name")==model.Name && Field(m,"language")=="pt_BR" &&
            Field(m,"status")=="APPROVED" && Field(m,"category")==model.Category &&
            m.TryGetProperty("components",out var components)&&components.ValueKind==JsonValueKind.Array&&components.GetArrayLength()==1 &&
            components.EnumerateArray().Any(c=>c.ValueKind==JsonValueKind.Object&&Field(c,"type")=="BODY"&&Field(c,"text")==model.Body));
    }
    public async Task<Result> SendAsync(string phone,string token,string recipient,WhatsAppTemplateCatalog.Model model,string[] parameters,CancellationToken ct)
    {
        if(!_config.GetValue<bool>("WhatsApp:Enabled")||!_config.GetValue<bool>("WhatsApp:CommercialSendingEnabled"))return new("CANCELADO",null);
        if(!WhatsAppSignupAssets.IdValido(phone)||NormalizePhone(recipient)!=recipient||parameters.Length!=model.Examples.Length)
            return new("CANCELADO",null);
        using var client=_http.CreateClient();
        using var req=Request(HttpMethod.Post,phone+"/messages",token);
        req.Content=JsonContent.Create(new {messaging_product="whatsapp",to=recipient,type="template",
            template=new {name=model.Name,language=new {code="pt_BR"},components=new[]{new {type="body",parameters=parameters.Select(p=>new {type="text",text=p}).ToArray()}}}});
        try
        {
            using var response=await client.SendAsync(req,ct);
            if(!response.IsSuccessStatusCode)return new("INCERTO",null);
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if(json.RootElement.TryGetProperty("messages",out var messages)&&messages.GetArrayLength()>0)
            {
                var id=Field(messages[0],"id");
                if(!string.IsNullOrEmpty(id))return new("ACEITO",id);
            }
            return new("INCERTO",null);
        }
        catch(HttpRequestException){return new("INCERTO",null);}
        catch(OperationCanceledException){return new("INCERTO",null);}
        catch(JsonException){return new("INCERTO",null);}
    }
}
