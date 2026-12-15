using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;

namespace SaaS.Api.Controllers;

public sealed record WhatsAppTestMessage(string Text);

[ApiController]
[Route("api/WhatsappBusiness/test-mode")]
[Authorize(Roles = "EMPRESA,AUTONOMO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WhatsAppTestModeController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<WhatsAppTestModeController> _logger;

    public WhatsAppTestModeController(IConfiguration config, IHttpClientFactory http, ILogger<WhatsAppTestModeController> logger)
    {
        _config = config;
        _http = http;
        _logger = logger;
    }

    private string? Setting(string key) => _config["WhatsApp:TestMode:" + key];
    private bool Allowed() => _config.GetValue<bool>("WhatsApp:Enabled")
        && _config.GetValue<bool>("WhatsApp:TestMode:Enabled")
        && int.TryParse(Setting("AllowedUserId"), out var allowed) && allowed > 0
        && User.TryGetUsuarioId(out var id) && id == allowed;

    private bool Ready() => WhatsAppSignupAssets.IdValido(Setting("PhoneNumberId"))
        && WhatsAppSignupAssets.IdValido(Setting("WabaId"))
        && !string.IsNullOrWhiteSpace(Setting("AccessToken"))
        && ValidRecipient(Setting("Recipient"))
        && System.Text.RegularExpressions.Regex.IsMatch(GraphVersion(), @"^v[0-9]+\.[0-9]+$");

    private string GraphVersion() => _config["WhatsApp:GraphVersion"] ?? "v25.0";

    private static bool ValidRecipient(string? value) =>
        value is { Length: >= 8 and <= 15 } && value[0] != '0' && value.All(char.IsAsciiDigit);

    [HttpGet("status")]
    public IActionResult Status()
    {
        if (!Allowed()) return NotFound();
        return Ok(new { habilitado = true, configurado = Ready(), phoneNumberId = Setting("PhoneNumberId"),
            wabaId = Setting("WabaId"), destinatario = Setting("Recipient") });
    }

    [HttpPost("vincular")]
    public async Task<IActionResult> Link([FromServices] WhatsAppStore store,[FromServices] PlanoAcessoService planos)
    {
        if(!Allowed() || !User.TryGetUsuarioId(out var owner))return NotFound();
        if(!Ready() || _config.GetValue<bool>("WhatsApp:CommercialSendingEnabled"))
            return Conflict(new {erro="Configure o ambiente de teste e mantenha os disparos comerciais desabilitados."});
        var plano=await planos.ConsultarAsync(owner);
        if(SaaS.Domain.Rules.WhatsAppPlano.LimiteMensal(plano.Plano,plano.AcessoAtivo)==0)return Forbid();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct=timeout.Token;
        using var client=_http.CreateClient();
        try
        {
            using var req=RequestTo(HttpMethod.Get,$"{Setting("WabaId")}/phone_numbers?fields=id,display_phone_number,verified_name&limit=100");
            using var response=await client.SendAsync(req,ct);
            if(!response.IsSuccessStatusCode)return await MetaError(response,"validar_numero",ct);
            using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if(!json.RootElement.TryGetProperty("data",out var list)||list.ValueKind!=JsonValueKind.Array)return StatusCode(502);
            foreach(var n in list.EnumerateArray())
            {
                if(!n.TryGetProperty("id",out var id)||id.GetString()!=Setting("PhoneNumberId"))continue;
                var number=n.TryGetProperty("display_phone_number",out var dn)?dn.GetString():null;
                var name=n.TryGetProperty("verified_name",out var vn)?vn.GetString():null;
                using var subscribe=RequestTo(HttpMethod.Post,$"{Setting("WabaId")}/subscribed_apps");
                using var sub=await client.SendAsync(subscribe,ct);
                if(!sub.IsSuccessStatusCode)return await MetaError(sub,"webhooks",ct);
                using var confirmation=JsonDocument.Parse(await sub.Content.ReadAsStringAsync(ct));
                if(!confirmation.RootElement.TryGetProperty("success",out var ok)||ok.ValueKind!=JsonValueKind.True)return StatusCode(502,new {erro="A Meta não confirmou a inscrição do webhook."});
                // Do not replace another connection or move the test number between tenants.
                await using var db=new Npgsql.NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
                await db.OpenAsync(ct);
                await using var tx=await db.BeginTransactionAsync(ct);
                await using var cmd=new Npgsql.NpgsqlCommand(@"
 INSERT INTO whatsapp_conexoes(usuario_id,waba_id,phone_number_id,token_cifrado,numero,nome_exibicao,status)
 VALUES(@id,@waba,@phone,@token,@number,@name,'CONECTADO')
 ON CONFLICT DO NOTHING",db,tx);
                cmd.Parameters.AddWithValue("id",owner);
                cmd.Parameters.AddWithValue("waba",Setting("WabaId")!);
                cmd.Parameters.AddWithValue("phone",Setting("PhoneNumberId")!);
                cmd.Parameters.AddWithValue("token",store.EncryptForTestConnection(Setting("AccessToken")!));
                cmd.Parameters.Add("number",NpgsqlTypes.NpgsqlDbType.Text).Value=(object?)number??DBNull.Value;
                cmd.Parameters.Add("name",NpgsqlTypes.NpgsqlDbType.Text).Value=(object?)name??DBNull.Value;
                if(await cmd.ExecuteNonQueryAsync(ct)!=1)return Conflict(new {erro="Já existe uma conexão para este estabelecimento ou número. Não foi substituída."});
                await tx.CommitAsync(ct);
                return Ok(new {conectado=true,homologacao=true,enviosDisponiveis=false,numero=number});
            }
            return Conflict(new {erro="Número não pertence à conta de teste configurada."});
        }
        catch(OperationCanceledException) when(!HttpContext.RequestAborted.IsCancellationRequested){return StatusCode(504,new {erro="Tempo limite na validação."});}
        catch(HttpRequestException){return StatusCode(502,new {erro="Falha de comunicação com a Meta."});}
        catch(JsonException){return StatusCode(502,new {erro="Resposta inesperada da Meta."});}
    }

    [HttpPost("enviar")]
    public async Task<IActionResult> Send([FromBody] WhatsAppTestMessage input)
    {
        if (!Allowed()) return NotFound();
        if (!Ready()) return StatusCode(503, new { erro = "Modo de teste incompleto.", codigo = "META_TEST_CONFIG" });
        if (string.IsNullOrWhiteSpace(input.Text) || input.Text.Length > 1000)
            return BadRequest(new { erro = "Informe uma mensagem de 1 a 1000 caracteres." });

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ct = timeout.Token;
        using var client = _http.CreateClient();
        try
        {
            // Confirmar que o token acessa a WABA configurada e que o remetente pertence a ela.
            using var verify = RequestTo(HttpMethod.Get, $"{Setting("WabaId")}/phone_numbers?fields=id&limit=100");
            using var verified = await client.SendAsync(verify, ct);
            if (!verified.IsSuccessStatusCode) return await MetaError(verified, "validar_numero", ct);
            using var numbers = JsonDocument.Parse(await verified.Content.ReadAsStringAsync(ct));
            if (!numbers.RootElement.TryGetProperty("data", out var list) || list.ValueKind != JsonValueKind.Array
                || !list.EnumerateArray().Any(n => n.TryGetProperty("id", out var id) && id.GetString() == Setting("PhoneNumberId")))
                return Conflict(new { erro = "O numero de teste nao pertence a WABA configurada.", codigo = "META_TEST_WABA" });

            using var request = RequestTo(HttpMethod.Post, $"{Setting("PhoneNumberId")}/messages");
            request.Content = JsonContent.Create(new { messaging_product = "whatsapp",
                to = Setting("Recipient"), type = "text", text = new { body = input.Text.Trim() } });
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) return await MetaError(response, "enviar", ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (!json.RootElement.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array
                || messages.GetArrayLength() == 0 || !messages[0].TryGetProperty("id", out var mid)
                || string.IsNullOrWhiteSpace(mid.GetString()))
                return StatusCode(502, new { erro = "Meta nao retornou ID da mensagem.", codigo = "META_TEST_RESPONSE" });
            return Ok(new { aceito = true, mensagemId = mid.GetString(), entregaConfirmada = false });
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            return StatusCode(504, new { erro = "Tempo limite na Meta; confira o webhook antes de reenviar." });
        }
        catch (HttpRequestException)
        {
            return StatusCode(502, new { erro = "Falha de comunicacao com a Meta; confira o webhook antes de reenviar." });
        }
        catch (JsonException)
        {
            return StatusCode(502, new { erro = "Resposta inesperada da Meta." });
        }
    }

    private HttpRequestMessage RequestTo(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"https://graph.facebook.com/{GraphVersion()}/{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Setting("AccessToken"));
        return request;
    }

    private async Task<IActionResult> MetaError(HttpResponseMessage response, string etapa, CancellationToken ct)
    {
        int? code = null, subcode = null;
        try
        {
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (json.RootElement.TryGetProperty("error", out var e))
            {
                if (e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var v)) code = v;
                if (e.TryGetProperty("error_subcode", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt32(out var sv)) subcode = sv;
            }
        }
        catch (JsonException) { }
        _logger.LogWarning("WhatsApp teste: etapa {Etapa}, HTTP {Http}, codigo {Code}, subcodigo {Subcode}.", etapa, (int)response.StatusCode, code, subcode);
        return StatusCode(502, new { erro = "A Meta recusou a operacao de teste.", etapa, metaCodigo = code, metaSubcodigo = subcode });
    }
}
