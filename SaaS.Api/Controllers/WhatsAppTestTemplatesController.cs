using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Domain.Rules;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/WhatsappBusiness/test-mode/modelos")]
[Authorize(Roles = "EMPRESA,AUTONOMO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WhatsAppTestTemplatesController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private static readonly SemaphoreSlim Gate = new(1,1);
    public WhatsAppTestTemplatesController(IConfiguration config,IHttpClientFactory http) { _config=config; _http=http; }
    private string? Setting(string key)=>_config["WhatsApp:TestMode:"+key];
    private string Version=>_config["WhatsApp:GraphVersion"]??"v25.0";
    private bool Allowed()=>_config.GetValue<bool>("WhatsApp:Enabled") && _config.GetValue<bool>("WhatsApp:TestMode:Enabled")
        && int.TryParse(Setting("AllowedUserId"),out var allowed) && allowed>0 && User.TryGetUsuarioId(out var id) && id==allowed;
    private bool Ready()=>WhatsAppSignupAssets.IdValido(Setting("WabaId")) && !string.IsNullOrWhiteSpace(Setting("AccessToken"))
        && System.Text.RegularExpressions.Regex.IsMatch(Version,@"^v[0-9]+\.[0-9]+$");

    private sealed record Model(string Key,string Name,string Title,string Category,string Body,string[] Examples);
    private static readonly Model[] Models={
        new("confirmacao","nexoelo_confirmacao_v1","Confirmação de agendamento","UTILITY","Olá, {{1}}. Seu agendamento de {{2}} em {{3}} foi confirmado para {{4}} às {{5}}. Obrigado.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("lembrete","nexoelo_lembrete_v1","Lembrete de atendimento","UTILITY","Olá, {{1}}. Lembramos do seu agendamento de {{2}} em {{3}}, no dia {{4}} às {{5}}. Até breve.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("cancelamento","nexoelo_cancelamento_v1","Cancelamento de agendamento","UTILITY","Olá, {{1}}. Seu agendamento de {{2}} em {{3}}, previsto para {{4}} às {{5}}, foi cancelado. Esta é uma atualização do seu agendamento.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("reagendamento","nexoelo_reagendamento_v1","Reagendamento","UTILITY","Olá, {{1}}. Seu agendamento de {{2}} em {{3}} foi alterado para {{4}} às {{5}}. Este é o novo horário confirmado.",new[]{"Pedro","Corte","Barbearia Exemplo","21/12/2026","15:00"}),
        new("recuperacao","nexoelo_recuperacao_v1","Recuperação de clientes","MARKETING","Olá, {{1}}! Faz algum tempo desde sua última visita a {{2}}. Que tal voltar para um novo atendimento? Responda SAIR se não quiser receber nossas novidades.",new[]{"Pedro","Barbearia Exemplo"})
    };
    private HttpRequestMessage Request(HttpMethod method,string query="")
    {
        var req=new HttpRequestMessage(method,$"https://graph.facebook.com/{Version}/{Setting("WabaId")}/message_templates{query}");
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Setting("AccessToken"));
        return req;
    }
    private static string? Field(JsonElement element,string key)=>element.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private async Task<JsonElement?> Find(HttpClient client,Model model,CancellationToken ct)
    {
        using var req=Request(HttpMethod.Get,"?fields=id,name,language,status,category,components&limit=100&name="+Uri.EscapeDataString(model.Name));
        using var response=await client.SendAsync(req,ct);
        if(!response.IsSuccessStatusCode)throw new MetaFailure((int)response.StatusCode,await Code(response,ct));
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!json.RootElement.TryGetProperty("data",out var data)||data.ValueKind!=JsonValueKind.Array)throw new JsonException();
        foreach(var item in data.EnumerateArray())
            if(Field(item,"name")==model.Name && Field(item,"language")=="pt_BR")return item.Clone();
        if(json.RootElement.TryGetProperty("paging",out var paging)&&Field(paging,"next")!=null)throw new JsonException("Incomplete template lookup");
        return null;
    }
    private static object Describe(Model m,JsonElement? remote)
    {
        var category=remote.HasValue?Field(remote.Value,"category"):null;
        var status=remote.HasValue?Field(remote.Value,"status"):null;
        bool matches=false;
        if(remote.HasValue && remote.Value.TryGetProperty("components",out var components)&&components.ValueKind==JsonValueKind.Array)
            matches=components.GetArrayLength()==1 && components.EnumerateArray().Any(c=>Field(c,"type")=="BODY"&&Field(c,"text")==m.Body);
        return new { chave=m.Key,nome=m.Name,titulo=m.Title,categoria=m.Category,idioma="pt_BR",texto=m.Body,
            exemplos=m.Examples,tokens=m.Category=="MARKETING"?WhatsAppPlano.CustoMarketing:WhatsAppPlano.CustoUtilidade,
            status=status??"NAO_CRIADO",categoriaMeta=category,compativel=matches && category==m.Category,
            aprovado=status=="APPROVED"&&matches&&category==m.Category, idMeta=remote.HasValue?Field(remote.Value,"id"):null };
    }
    [HttpGet]
    public async Task<IActionResult> List()
    {
        if(!Allowed())return NotFound();
        if(!Ready())return StatusCode(503,new {erro="Configuração de teste incompleta."});
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client=_http.CreateClient();
        try {
            var result=await Task.WhenAll(Models.Select(async m=>Describe(m,await Find(client,m,timeout.Token))));
            return Ok(new {modelos=result,enviosDisponiveis=false});
        } catch(MetaFailure e){return StatusCode(502,new {erro="A Meta recusou a consulta de modelos.",metaCodigo=e.Code});}
        catch(OperationCanceledException) when(!HttpContext.RequestAborted.IsCancellationRequested){return StatusCode(504,new {erro="Tempo limite na Meta."});}
        catch(HttpRequestException){return StatusCode(502,new {erro="Falha de comunicação com a Meta."});}
        catch(JsonException){return StatusCode(502,new {erro="Resposta incompleta da Meta."});}
    }
    [HttpPost("{chave}")]
    public async Task<IActionResult> Create(string chave)
    {
        if(!Allowed())return NotFound();
        if(!Ready())return StatusCode(503,new {erro="Configuração de teste incompleta."});
        var model=Models.FirstOrDefault(m=>m.Key==chave);
        if(model==null)return NotFound();
        if(!await Gate.WaitAsync(0,HttpContext.RequestAborted))return Conflict(new {erro="Outra criação em andamento."});
        try {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(18));
            var ct=timeout.Token;
            using var client=_http.CreateClient();
            var existing=await Find(client,model,ct);
            if(existing.HasValue)return Ok(new {existente=true,modelo=Describe(model,existing)});
            using var req=Request(HttpMethod.Post);
            req.Content=JsonContent.Create(new {name=model.Name,language="pt_BR",category=model.Category,
                parameter_format="POSITIONAL",components=new[]{new {type="BODY",text=model.Body,example=new {body_text=new[]{model.Examples}}}}});
            using var response=await client.SendAsync(req,ct);
            if(!response.IsSuccessStatusCode)
            {
                using var failure=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if(!failure.RootElement.TryGetProperty("error",out var e)||e.ValueKind!=JsonValueKind.Object)
                    return StatusCode(502,new {erro="A Meta recusou a criação do modelo."});
                int? Number(string k)=>e.TryGetProperty(k,out var v)&&v.ValueKind==JsonValueKind.Number&&v.TryGetInt32(out var n)?n:null;
                string? Safe(string k)
                {
                    var value=Field(e,k);
                    if(value==null)return null;
                    var secret=Setting("AccessToken");
                    if(!string.IsNullOrEmpty(secret))value=value.Replace(secret,"[oculto]");
                    value=System.Text.RegularExpressions.Regex.Replace(value,@"(?i)(access_token|client_secret|authorization)\s*[:=]\s*[^\s&,]+","$1=[oculto]");
                    return value.Length>500?value[..500]:value;
                }
                return StatusCode(502,new {erro="A Meta recusou a criação do modelo.",metaCodigo=Number("code"),metaSubcodigo=Number("error_subcode"),
                    metaDetalhe=Safe("error_user_msg")??Safe("message"),metaTitulo=Safe("error_user_title"),metaTraceId=Safe("fbtrace_id")});
            }
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var id=Field(json.RootElement,"id");
            if(string.IsNullOrWhiteSpace(id))throw new JsonException();
            return Ok(new {existente=false,idMeta=id,status=Field(json.RootElement,"status"),categoriaMeta=Field(json.RootElement,"category")});
        } catch(MetaFailure e){return StatusCode(502,new {erro="A Meta recusou a consulta de modelos.",metaCodigo=e.Code});}
        catch(OperationCanceledException) when(!HttpContext.RequestAborted.IsCancellationRequested){return StatusCode(504,new {erro="Tempo limite. Atualize a lista antes de tentar novamente."});}
        catch(HttpRequestException){return StatusCode(502,new {erro="Falha de comunicação. Atualize a lista antes de tentar novamente."});}
        catch(JsonException){return StatusCode(502,new {erro="Resposta incompleta. Atualize a lista antes de tentar novamente."});}
        finally {Gate.Release();}
    }
    private sealed class MetaFailure : Exception
    {
        public int? Code {get;}
        public MetaFailure(int status,int? code):base("Meta HTTP "+status){Code=code;}
    }
    private static async Task<int?> Code(HttpResponseMessage response,CancellationToken ct)
    {
        try {using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if(json.RootElement.TryGetProperty("error",out var e)&&e.TryGetProperty("code",out var c)&&c.ValueKind==JsonValueKind.Number&&c.TryGetInt32(out var n))return n;
        } catch(JsonException){}
        return null;
    }
}
