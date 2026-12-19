using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Domain.Rules;
using Model = SaaS.Api.Services.WhatsAppTemplateCatalog.Model;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/WhatsappBusiness/modelos")]
[Authorize(Roles = "EMPRESA,AUTONOMO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WhatsAppCommercialTemplatesController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private static readonly SemaphoreSlim Gate = new(1,1);
    public WhatsAppCommercialTemplatesController(IConfiguration config,IHttpClientFactory http,PlanoAcessoService plans,WhatsAppStore store) { _config=config; _http=http;_plans=plans;_store=store; }
    private readonly PlanoAcessoService _plans;
    private readonly WhatsAppStore _store;
    private string? _waba,_token;
    private bool _marketing;
    private int _owner;
    private string? Setting(string key)=>key=="WabaId"?_waba:key=="AccessToken"?_token:null;
    private async Task<bool> LoadAsync()
    {
        if(!_config.GetValue<bool>("WhatsApp:Enabled")||!User.TryGetUsuarioId(out var id))return false;
        var plan=await _plans.ConsultarAsync(id);
        if(WhatsAppPlano.LimiteMensal(plan.Plano,plan.AcessoAtivo)==0)return false;
        _owner=id;
        _marketing=WhatsAppPlano.LimiteMarketing(plan.Plano,plan.AcessoAtivo)>0;
        await using var db=new Npgsql.NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));await db.OpenAsync();
        await using var cmd=new Npgsql.NpgsqlCommand("SELECT waba_id,token_cifrado FROM whatsapp_conexoes WHERE usuario_id=@id AND status='CONECTADO'",db);
        cmd.Parameters.AddWithValue("id",id);
        await using var rd=await cmd.ExecuteReaderAsync();
        if(!await rd.ReadAsync())return false;
        _waba=rd.GetString(0);_token=_store.DecryptToken(rd.GetString(1));return true;
    }
    private string Version=>_config["WhatsApp:GraphVersion"]??"v25.0";
    private bool Ready()=>WhatsAppSignupAssets.IdValido(Setting("WabaId")) && !string.IsNullOrWhiteSpace(Setting("AccessToken"))
        && System.Text.RegularExpressions.Regex.IsMatch(Version,@"^v[0-9]+\.[0-9]+$");

    private IEnumerable<Model> Models => WhatsAppTemplateCatalog.All.Where(m=>_marketing||m.Category!="MARKETING");
    private HttpRequestMessage CreateMetaRequest(HttpMethod method,string query="")
    {
        var req=new HttpRequestMessage(method,$"https://graph.facebook.com/{Version}/{Setting("WabaId")}/message_templates{query}");
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",Setting("AccessToken"));
        return req;
    }
    private static string? Field(JsonElement element,string key)=>element.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?v.GetString():null;
    private async Task<JsonElement?> Find(HttpClient client,Model model,CancellationToken ct)
    {
        using var req=CreateMetaRequest(HttpMethod.Get,"?fields=id,name,language,status,category,components&limit=100&name="+Uri.EscapeDataString(model.Name));
        using var response=await client.SendAsync(req,ct);
        if(!response.IsSuccessStatusCode)throw new MetaFailure((int)response.StatusCode,await Code(response,ct));
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if(!json.RootElement.TryGetProperty("data",out var data)||data.ValueKind!=JsonValueKind.Array)throw new JsonException();
        foreach(var item in data.EnumerateArray())
            if(Field(item,"name")==model.Name && Field(item,"language")=="pt_BR")return item.Clone();
        if(json.RootElement.TryGetProperty("paging",out var paging)&&Field(paging,"next")!=null)throw new JsonException("Incomplete template lookup");
        return null;
    }
    private object Describe(Model m,JsonElement? remote)
    {
        var category=remote.HasValue?Field(remote.Value,"category"):null;
        var status=remote.HasValue?Field(remote.Value,"status"):null;
        bool matches=false;
        if(remote.HasValue && remote.Value.TryGetProperty("components",out var components)&&components.ValueKind==JsonValueKind.Array)
            matches=components.GetArrayLength()==1 && components.EnumerateArray().Any(c=>Field(c,"type")=="BODY"&&Field(c,"text")==m.Body);
        return new { chave=m.Key,nome=m.Name,titulo=m.Title,categoria=m.Category,idioma="pt_BR",texto=m.Body,
            exemplos=m.Examples,tokens=m.Category=="MARKETING"?WhatsAppPlano.CustoMarketing:WhatsAppPlano.CustoUtilidade,
            status=status??"NAO_CRIADO",categoriaMeta=category,compativel=matches && category==m.Category,
            aprovado=status=="APPROVED"&&matches&&category==m.Category,
            envioDisponivel=status=="APPROVED"&&matches&&category==m.Category&&WhatsAppDispatchPolicy.CommercialAvailable(_config,_owner), idMeta=remote.HasValue?Field(remote.Value,"id"):null };
    }
    [HttpGet]
    public async Task<IActionResult> List()
    {
        if(!await LoadAsync())return NotFound();
        if(!Ready())return StatusCode(503,new {erro="Conexão comercial incompleta."});
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var client=_http.CreateClient();
        try {
            var result=await Task.WhenAll(Models.Select(async m=>Describe(m,await Find(client,m,timeout.Token))));
            return Ok(new {modelos=result,enviosDisponiveis=WhatsAppDispatchPolicy.CommercialAvailable(_config,_owner)});
        } catch(MetaFailure e){return StatusCode(502,new {erro="A Meta recusou a consulta de modelos.",metaCodigo=e.Code});}
        catch(OperationCanceledException) when(!HttpContext.RequestAborted.IsCancellationRequested){return StatusCode(504,new {erro="Tempo limite na Meta."});}
        catch(HttpRequestException){return StatusCode(502,new {erro="Falha de comunicação com a Meta."});}
        catch(JsonException){return StatusCode(502,new {erro="Resposta incompleta da Meta."});}
    }
    [HttpPost("{chave}")]
    public async Task<IActionResult> Create(string chave)
    {
        if(!await LoadAsync())return NotFound();
        if(!Ready())return StatusCode(503,new {erro="Conexão comercial incompleta."});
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
            using var req=CreateMetaRequest(HttpMethod.Post);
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
