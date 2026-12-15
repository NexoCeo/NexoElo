using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Domain.Rules;

namespace SaaS.Api.Controllers;

public sealed record ConectarWhatsApp(string Code,string? WabaId,string PhoneNumberId,string[]? MessagingAccountIds=null,bool Coexistencia=false);
public sealed record PreferenciasWhatsApp(bool Confirmacoes,bool Lembretes,bool Promocoes,int HorasAntecedencia,decimal LimiteMensalReais);

[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "EMPRESA,AUTONOMO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WhatsappBusinessController : ControllerBase
{
    private readonly PlanoAcessoService _planos;
    private readonly WhatsAppStore _store;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<WhatsappBusinessController> _logger;
    public WhatsappBusinessController(PlanoAcessoService planos,WhatsAppStore store,IConfiguration config,IHttpClientFactory http,ILogger<WhatsappBusinessController> logger)
    { _planos=planos;_store=store;_config=config;_http=http;_logger=logger; }

    private async Task<(int Id,int Limite,int LimiteMarketing)?> AcessoWhatsApp()
    {
        if(!User.TryGetUsuarioId(out var id) || !(User.IsInRole("EMPRESA") || User.IsInRole("AUTONOMO")))return null;
        var access=await _planos.ConsultarAsync(id);
        var limite=WhatsAppPlano.LimiteMensal(access.Plano,access.AcessoAtivo);
        return limite>0?(id,limite,WhatsAppPlano.LimiteMarketing(access.Plano,access.AcessoAtivo)):null;
    }
    private async Task<int?> Owner()=>(await AcessoWhatsApp())?.Id;
    private IActionResult Denied()=>StatusCode(403,new {erro="WhatsApp Business disponível nos planos Intermediário e Premium ativos."});

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        var acesso=await AcessoWhatsApp(); if(acesso is null)return Denied();
        return Ok(await _store.Status(acesso.Value.Id,acesso.Value.Limite,acesso.Value.LimiteMarketing,Ready()));
    }

    private bool Ready()=>!string.IsNullOrWhiteSpace(_config["WhatsApp:AppId"])
       && !string.IsNullOrWhiteSpace(_config["WhatsApp:ConfigurationId"])
       && !string.IsNullOrWhiteSpace(_config["WhatsApp:AppSecret"])
       && !string.IsNullOrWhiteSpace(_config["WhatsApp:EncryptionKey"])
       && _config.GetValue<bool>("WhatsApp:Enabled");

    [HttpGet("signup-config")]
    public async Task<IActionResult> Signup()
    {
        if(await Owner() is null)return Denied();
        if(!Ready())return StatusCode(503,new {erro="Integracao em configuracao."});
        return Ok(new {appId=_config["WhatsApp:AppId"],configurationId=_config["WhatsApp:ConfigurationId"],graphVersion=_config["WhatsApp:GraphVersion"]??"v23.0"});
    }

    [HttpPost("conectar")]
    public async Task<IActionResult> Connect([FromBody] ConectarWhatsApp input)
    {
        var id=await Owner();if(id is null)return Denied();
        if(!Ready())return StatusCode(503,new {erro="Integracao indisponivel."});
        if(string.IsNullOrWhiteSpace(input.Code)||input.Code.Length>4096||!WhatsAppSignupAssets.IdValido(input.PhoneNumberId))
            return BadRequest(new {erro="Informacoes obrigatorias ou identificadores invalidos.",codigo="META_SIGNUP_IDS"});
        var contas=WhatsAppSignupAssets.Contas(input.WabaId,input.MessagingAccountIds);
        if(contas.Length==0)return BadRequest(new {erro="A Meta nao retornou uma conta de mensagens valida.",codigo="META_SIGNUP_IDS"});

        var graph=_config["WhatsApp:GraphVersion"] ?? "v23.0";
        using var client=_http.CreateClient();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(16));
        var ct=timeout.Token;
        string etapa="oauth";
        try
        {
            // Trocar o codigo uma unica vez. Nunca persistir codigo ou expor credenciais.
            using var response=await client.PostAsync($"https://graph.facebook.com/{graph}/oauth/access_token",
                new FormUrlEncodedContent(new Dictionary<string,string>
                {
                    ["client_id"]=_config["WhatsApp:AppId"]!,
                    ["client_secret"]=_config["WhatsApp:AppSecret"]!,
                    ["code"]=input.Code
                }),ct);
            if(!response.IsSuccessStatusCode)
                return await MetaErro(response,etapa,id.Value,"A Meta recusou a autorizacao. Tente novamente.",ct);
            using var body=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if(!body.RootElement.TryGetProperty("access_token",out var node)||node.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(node.GetString()))
                return BadRequest(new {erro="A Meta nao retornou uma credencial valida.",codigo="META_TOKEN_INVALIDO"});
            var token=node.GetString()!;

            // v5 retorna os IDs das Messaging Accounts; v4 retorna waba_id.
            // Nao escolher a primeira conta sem conferir o numero com o token concedido.
            etapa="validar_numero";
            string? conta=null,displayNumber=null,displayName=null;
            foreach(var candidata in contas)
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,$"https://graph.facebook.com/{graph}/{candidata}/phone_numbers?fields=id,display_phone_number,verified_name&limit=100");
                request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var verified=await client.SendAsync(request,ct);
                if(!verified.IsSuccessStatusCode)
                {
                    await RegistrarErro(verified,etapa,id.Value,ct);
                    continue;
                }
                using var numbers=JsonDocument.Parse(await verified.Content.ReadAsStringAsync(ct));
                if(numbers.RootElement.TryGetProperty("data",out var arr)&&arr.ValueKind==JsonValueKind.Array)
                    foreach(var item in arr.EnumerateArray())
                        if(item.TryGetProperty("id",out var n)&&n.GetString()==input.PhoneNumberId)
                        {
                            conta=candidata;
                            if(item.TryGetProperty("display_phone_number",out var dn))displayNumber=dn.GetString();
                            if(item.TryGetProperty("verified_name",out var vn))displayName=vn.GetString();
                            break;
                        }
                if(conta!=null)break;
            }
            if(conta==null)return BadRequest(new {erro="O numero nao foi encontrado nas contas autorizadas pela Meta.",codigo="META_NUMERO_NAO_AUTORIZADO"});

            if(input.Coexistencia)
            {
                // O numero do app ja esta registrado. Nunca chamar /register ou /deregister.
                etapa="validar_coexistencia";
                using var check=new HttpRequestMessage(HttpMethod.Get,$"https://graph.facebook.com/{graph}/{input.PhoneNumberId}?fields=is_on_biz_app,platform_type");
                check.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
                using var status=await client.SendAsync(check,ct);
                if(!status.IsSuccessStatusCode)return await MetaErro(status,etapa,id.Value,"Nao foi possivel confirmar a coexistencia na Meta.",ct);
                using var info=JsonDocument.Parse(await status.Content.ReadAsStringAsync(ct));
                if(!WhatsAppSignupAssets.CoexistenciaConfirmada(info.RootElement))
                    return BadRequest(new {erro="A Meta ainda nao confirmou o numero no WhatsApp Business e Cloud API.",codigo="META_COEXISTENCIA_PENDENTE"});
            }

            etapa="webhooks";
            using var subscribe=new HttpRequestMessage(HttpMethod.Post,$"https://graph.facebook.com/{graph}/{conta}/subscribed_apps");
            subscribe.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
            using var subscribed=await client.SendAsync(subscribe,ct);
            if(!subscribed.IsSuccessStatusCode)return await MetaErro(subscribed,etapa,id.Value,"A Meta nao autorizou a assinatura de webhooks da conta.",ct);
            using var result=JsonDocument.Parse(await subscribed.Content.ReadAsStringAsync(ct));
            if(!result.RootElement.TryGetProperty("success",out var ok)||ok.ValueKind!=JsonValueKind.True)
                return BadRequest(new {erro="A Meta nao confirmou a assinatura dos webhooks.",codigo="META_WEBHOOK_PENDENTE"});

            etapa="salvar_conexao";
            try {await _store.SaveConnection(id.Value,conta,input.PhoneNumberId,token,displayNumber,displayName);}
            catch(Npgsql.PostgresException ex) when(ex.SqlState=="23505"){return Conflict(new {erro="Este numero ja pertence a outro estabelecimento.",codigo="META_NUMERO_EM_USO_NEXOELO"});}
            _logger.LogInformation("WhatsApp signup: vinculo salvo para usuario {UsuarioId}; coexistencia solicitada {Coexistencia}. Envios ainda desabilitados.",id.Value,input.Coexistencia);
            return Ok(new {conectado=true,coexistencia=input.Coexistencia,sincronizacaoPendente=input.Coexistencia,enviosDisponiveis=false});
        }
        catch(OperationCanceledException) when(!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning("WhatsApp signup: timeout em {Etapa} para usuario {UsuarioId}.",etapa,id.Value);
            return StatusCode(504,new {erro="Tempo limite na conexao com a Meta.",codigo="META_TIMEOUT",etapa});
        }
        catch(HttpRequestException)
        {
            _logger.LogWarning("WhatsApp signup: falha de rede em {Etapa} para usuario {UsuarioId}.",etapa,id.Value);
            return StatusCode(502,new {erro="Falha de comunicacao com a Meta.",codigo="META_REDE",etapa});
        }
        catch(JsonException)
        {
            _logger.LogWarning("WhatsApp signup: resposta invalida em {Etapa} para usuario {UsuarioId}.",etapa,id.Value);
            return StatusCode(502,new {erro="Resposta inesperada da Meta.",codigo="META_RESPOSTA",etapa});
        }
    }

    private async Task<IActionResult> MetaErro(HttpResponseMessage response,string etapa,int id,string mensagem,CancellationToken ct)
    {
        var (code,subcode)=await RegistrarErro(response,etapa,id,ct);
        return BadRequest(new {erro=mensagem,codigo="META_"+etapa.ToUpperInvariant(),etapa,metaCodigo=code,metaSubcodigo=subcode});
    }

    private async Task<(int? Code,int? Subcode)> RegistrarErro(HttpResponseMessage response,string etapa,int id,CancellationToken ct)
    {
        int? code=null,subcode=null;
        try
        {
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if(json.RootElement.TryGetProperty("error",out var error)&&error.ValueKind==JsonValueKind.Object)
            {
                if(error.TryGetProperty("code",out var c)&&c.ValueKind==JsonValueKind.Number&&c.TryGetInt32(out var v))code=v;
                if(error.TryGetProperty("error_subcode",out var s)&&s.ValueKind==JsonValueKind.Number&&s.TryGetInt32(out var sv))subcode=sv;
            }
        }
        catch(JsonException) { }
        _logger.LogWarning("WhatsApp signup: usuario {UsuarioId}, etapa {Etapa}, HTTP {Http}, codigo Meta {Code}, subcodigo {Subcode}.",id,etapa,(int)response.StatusCode,code,subcode);
        return (code,subcode);
    }

    [HttpPut("preferencias")]
    public async Task<IActionResult> Preferences([FromBody] PreferenciasWhatsApp pref)
    {
        var acesso=await AcessoWhatsApp();if(acesso is null)return Denied();
        if(pref.Promocoes && acesso.Value.LimiteMarketing==0)return StatusCode(403,new {erro="Campanhas promocionais exclusivas do plano Premium.",codigo="WHATSAPP_MARKETING_PLANO"});
        var id=acesso.Value.Id;
        if(pref.HorasAntecedencia is <1 or >168 || pref.LimiteMensalReais is <0 or >100000)
            return BadRequest(new {erro="Configuracoes fora dos limites permitidos."});
        try {await _store.UpdatePreferences(id,pref.Confirmacoes,pref.Lembretes,pref.Promocoes,pref.HorasAntecedencia,pref.LimiteMensalReais);}
        catch(KeyNotFoundException){return NotFound(new {erro="Conexao nao encontrada."});}
        return NoContent();
    }

    [HttpPost("desconectar")]
    public async Task<IActionResult> Disconnect()
    {
        var id=await Owner();if(id is null)return Denied();
        await _store.Disconnect(id.Value);
        return NoContent();
    }
}
