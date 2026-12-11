using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;
using SaaS.Api.Services;
using Stripe;
using Stripe.Checkout;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace SaaS.Api.Controllers;

/// <summary>Pagamentos de atendimentos. Não reutiliza nem altera o faturamento das assinaturas.</summary>
[ApiController]
[Route("api/pagamentos-agendamento")]
[TypeFilter(typeof(StripeConnectSchemaFilter))]
public sealed class PagamentosAgendamentoController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly ILogger<PagamentosAgendamentoController> _logger;
    private readonly string _connectionString;
    private StripeClient StripeClient => new(Required("Stripe:SecretKey"));

    public PagamentosAgendamentoController(IConfiguration config, ILogger<PagamentosAgendamentoController> logger)
    {
        _config = config;
        _logger = logger;
        _connectionString = config.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Banco de dados não configurado.");
    }

    public sealed record ModoPagamentoRequest(string Modalidade);
    public sealed record ConfiguracaoPagamentoResponse(string Modalidade, bool OnlineDisponivel,
        bool ContaConectada, string? ContaStripe = null,
        int TarifaCartaoBps = 399, long TarifaCartaoFixaCentavos = 39,
        int TarifaPixBps = 119, long TarifaPixCentavos = 0, bool PixDisponivel = false, bool CartaoDisponivel = false, StripeConnectSituacao? Situacao = null);
    public sealed record CheckoutRequest(string? Meio, long? TotalEsperadoCentavos = null);
    public sealed record ConectarRequest(string? TipoPessoa = null, bool AutorizaDados = false);
    private sealed record Cobranca(int AgendamentoId, int RecebedorId, int ClienteId, decimal Valor,
        string StatusAgendamento, string Modalidade, string? ContaStripe);

    private string FrontendBaseUrl()
    {
        // Reutiliza somente a origem pública do frontend já autorizada no CORS.
        // Nunca utilize diretamente uma origem fornecida pelo cliente (Origin/Referer),
        // pois as URLs de retorno são transmitidas à Stripe.
        var origins = _config.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        var found = origins
            .Select(value => value?.Trim().TrimEnd('/'))
            .Where(value => Uri.TryCreate(value, UriKind.Absolute, out var uri)
                && uri.Scheme == Uri.UriSchemeHttps
                && uri.Host.Equals("nexoelo.nexoceo.com.br", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (found.Length != 1)
            throw new InvalidOperationException(
                "Configure https://nexoelo.nexoceo.com.br em Cors:AllowedOrigins para o retorno dos pagamentos.");

        return found[0]!;
    }

    private string Required(string name) => !string.IsNullOrWhiteSpace(_config[name])
        ? _config[name]! : throw new InvalidOperationException("Configuração ausente: " + name);

    private async Task<NpgsqlConnection> OpenAsync()
    {
        var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task<bool> RecebedorAutorizado(NpgsqlConnection conn, int id)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM USUARIOS WHERE ID_USUARIO=@id AND TIPO_USUARIO IN ('EMPRESA','AUTONOMO'))",conn);
        cmd.Parameters.AddWithValue("id", id);
        return (bool)(await cmd.ExecuteScalarAsync() ?? false);
    }

    private async Task GarantirSchema(NpgsqlConnection conn)
    {
        await using var cmd=new NpgsqlCommand(@"SELECT to_regclass('public.configuracoes_pagamento_stripe') IS NOT NULL
            AND to_regclass('public.pagamentos_stripe_webhooks') IS NOT NULL
            AND EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='pagamentos_agendamento_asaas' AND column_name='stripe_conta_id')
            AND EXISTS(SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='usuarios' AND column_name='cpf_cnpj')",conn);
        if(await cmd.ExecuteScalarAsync() is not true)throw new StripeConnectSchemaException();
    }
    private async Task<(string Modalidade, string? Conta)> LerConfig(NpgsqlConnection conn, int recebedorId)
    {
        await GarantirSchema(conn);
        await using var cmd = new NpgsqlCommand(@"
            SELECT MODALIDADE, STRIPE_CONNECTED_ACCOUNT_ID
              FROM CONFIGURACOES_PAGAMENTO_STRIPE WHERE USUARIO_FK=@id",conn);
        cmd.Parameters.AddWithValue("id", recebedorId);
        await using var rd = await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return ("PRESENCIAL", null);
        return (rd.GetString(0), rd.IsDBNull(1) ? null : rd.GetString(1));
    }

    private bool ConnectHabilitado
    {
        get
        {
            if(!_config.GetValue<bool>("PagamentoAgendamento:ConnectHabilitado"))return false;
            var secret=_config["Stripe:SecretKey"]??"";
            var publica=_config["PagamentoAgendamento:StripePublishableKey"]??"";
            var teste=secret.StartsWith("sk_test_")||secret.StartsWith("rk_test_");
            var producao=secret.StartsWith("sk_live_")||secret.StartsWith("rk_live_");
            return ((teste&&publica.StartsWith("pk_test_"))||(producao&&publica.StartsWith("pk_live_")))
                && !string.IsNullOrWhiteSpace(_config["PagamentoAgendamento:ConnectWebhookSecret"]);
        }
    }
    private async Task<StripeConnectSituacao> ConsultarSituacao(string? accountId)
    {
        if(!ConnectHabilitado)return StripeConnectSituacao.Indisponivel("CONFIGURACAO_INDISPONIVEL");
        if(string.IsNullOrWhiteSpace(accountId))return StripeConnectSituacao.Indisponivel("NAO_CADASTRADA");
        try
        {
            using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(20)};
            client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",Required("Stripe:SecretKey"));
            client.DefaultRequestHeaders.Add("Stripe-Version","2026-11-18.endive");
            using var response=await client.GetAsync("https://api.stripe.com/v2/core/accounts/"+Uri.EscapeDataString(accountId)+"?include%5B0%5D=configuration.merchant&include%5B1%5D=requirements");
            if(!response.IsSuccessStatusCode){
                _logger.LogWarning("Consulta Stripe Connect recusada: HTTP {Status}",(int)response.StatusCode);
                return StripeConnectSituacao.Indisponivel("CONSULTA_INDISPONIVEL");
            }
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var situacao=StripeConnectSituacao.Ler(doc.RootElement);
            if(situacao.Estado is "RESTRITA" or "CONSULTA_INDISPONIVEL")return situacao;
            // Pix não é uma capability de Accounts v2: usar a projeção v1 da mesma conta.
            try { return situacao.ComPix(await ConsultarOuSolicitarPix(accountId,false)); }
            catch(Exception ex) when(ex is HttpRequestException or JsonException or TaskCanceledException)
            {
                _logger.LogWarning("Consulta Pix indisponível: {Tipo}",ex.GetType().Name);
                return situacao.ComPix("CONSULTA_INDISPONIVEL");
            }
        }
        catch(Exception ex) when(ex is HttpRequestException or JsonException or TaskCanceledException)
        {_logger.LogWarning("Consulta Stripe Connect indisponível: {Tipo}",ex.GetType().Name);return StripeConnectSituacao.Indisponivel("CONSULTA_INDISPONIVEL");}
    }
    private async Task<(bool Cartao,bool Pix)> Capacidades(string? accountId)
    {
        var status=await ConsultarSituacao(accountId);
        return (status.RepassesAtivos&&status.CartaoAtivo,status.RepassesAtivos&&status.PixAtivo);
    }
    private async Task<bool> ContaApta(string? accountId)
    {var cap=await Capacidades(accountId);return cap.Cartao||cap.Pix;}
    private async Task<ConfiguracaoPagamentoResponse> Resposta(string modalidade,string? conta,bool publica=false)
    {
        var status=await ConsultarSituacao(conta);
        var cartao=status.RepassesAtivos&&status.CartaoAtivo;
        var pix=status.RepassesAtivos&&status.PixAtivo;
        var apta=cartao||pix;
        if(!apta&&modalidade=="ONLINE")modalidade="PRESENCIAL";
        return new(modalidade,apta&&modalidade is ("ONLINE" or "AMBOS"),apta,publica?null:conta,
            TarifaPercentualBps(),TarifaFixaCentavos(),TarifaPixBps(),0,pix,cartao,publica?null:status);
    }
    [HttpGet("configuracao/{recebedorId:int}")]
    [AllowAnonymous]
    public async Task<IActionResult> ConfiguracaoPublica(int recebedorId)
    {
        await using var conn = await OpenAsync();
        if (!await RecebedorAutorizado(conn, recebedorId)) return NotFound();
        var (modalidade, conta) = await LerConfig(conn, recebedorId);
        return Ok(await Resposta(modalidade,conta,true));
    }

    [HttpGet("minha-configuracao")]
    [Authorize(Roles = "EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> MinhaConfiguracao()
    {
        if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
        await using var conn = await OpenAsync();
        var (modalidade, conta) = await LerConfig(conn,id);
        return Ok(await Resposta(modalidade,conta));
    }

    private async Task<string> ConsultarOuSolicitarPix(string conta,bool solicitar)
    {
        using var client=new HttpClient{Timeout=TimeSpan.FromSeconds(12)};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",Required("Stripe:SecretKey"));
        client.DefaultRequestHeaders.Add("Stripe-Version","2026-11-18.endive");
        return await StripePixCapability.Executar(client,conta,solicitar,_logger);
    }

    [HttpPost("habilitar-pix")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> HabilitarPix()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(!ConnectHabilitado)return StatusCode(503,new {erro="Stripe Connect não habilitado."});
        await using var conn=await OpenAsync();
        var (modalidade,conta)=await LerConfig(conn,id);
        if(string.IsNullOrWhiteSpace(conta))return Conflict(new {erro="Configure a conta recebedora primeiro."});
        try
        {
            var estado=await ConsultarOuSolicitarPix(conta,true);
            var resposta=await Resposta(modalidade,conta);
            // A consulta pode estar temporariamente indisponível; nunca liberar a cobrança
            // com base apenas no envio da solicitação.
            return Ok(new { Configuracao=resposta, PixEstado=estado });
        }
        catch(StripeConnectConsultaException ex)
        {
            _logger.LogWarning("Solicitação Pix Stripe recusada; recebedor {Id}; HTTP {Status}; código {Codigo}; request {RequestId}",id,ex.Status,ex.Codigo,ex.RequestId);
            return StatusCode(ex.Status>=500||ex.Status==429?503:422,new {
                erro="A Stripe não permitiu habilitar o Pix por API nesta conta. Verifique as formas de pagamento da conta conectada no painel Stripe ou entre em contato com o suporte.",
                codigo=ex.Codigo,httpStripe=ex.Status,stripeRequestId=ex.RequestId });
        }
        catch(Exception ex) when(ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            _logger.LogWarning("Solicitação Pix Stripe indisponível: {Tipo}",ex.GetType().Name);
            return StatusCode(503,new {erro="Não foi possível confirmar a solicitação Pix. Atualize a situação e tente novamente."});
        }
    }

    [HttpPut("minha-configuracao")]
    [Authorize(Roles = "EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> SalvarConfiguracao([FromBody] ModoPagamentoRequest request)
    {
        if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
        var modo = request.Modalidade?.Trim().ToUpperInvariant();
        if (modo is not ("PRESENCIAL" or "ONLINE" or "AMBOS"))
            return BadRequest(new { erro = "Modalidade inválida." });
        await using var conn = await OpenAsync();
        if (modo != "PRESENCIAL")
        {
            var (_, conta) = await LerConfig(conn, id);
            if (!await ContaApta(conta))
                return Conflict(new { erro = "Conecte e habilite sua conta Stripe antes de ativar pagamentos online." });
        }
        await using var cmd = new NpgsqlCommand(@"
            INSERT INTO CONFIGURACOES_PAGAMENTO_STRIPE(USUARIO_FK,MODALIDADE)
            VALUES(@id,@modo)
            ON CONFLICT(USUARIO_FK) DO UPDATE SET MODALIDADE=EXCLUDED.MODALIDADE,
                ATUALIZADO_EM=NOW()", conn);
        cmd.Parameters.AddWithValue("id",id);
        cmd.Parameters.AddWithValue("modo",modo!);
        await cmd.ExecuteNonQueryAsync();
        var (_,contaSalva)=await LerConfig(conn,id);
        return Ok(await Resposta(modo!,contaSalva));
    }

    // Reutiliza apenas dados do titular autenticado; nunca presume representante,
    // estrutura societária, endereço residencial, atividade econômica ou aceite dos termos.
    private async Task<Dictionary<string,object>> DadosConnect(NpgsqlConnection conn,int id,string? tipo)
    {
        await using var cmd=new NpgsqlCommand(@"SELECT U.nome_usuario,U.email_usuario,U.telefone_usuario,
            U.cpf_cnpj,E.nome_fantasia,U.tipo_usuario
            FROM usuarios U LEFT JOIN empresas E ON E.usuario_fk=U.id_usuario
            WHERE U.id_usuario=@id AND U.tipo_usuario IN ('EMPRESA','AUTONOMO')",conn);
        cmd.Parameters.AddWithValue("id",id);
        await using var rd=await cmd.ExecuteReaderAsync();
        if(!await rd.ReadAsync())throw new InvalidOperationException("Prestador não encontrado.");
        string? Get(int col)=>rd.IsDBNull(col)?null:rd.GetString(col).Trim();
        return StripeConnectPrefill.Criar(Get(0),Get(1),Get(2),Get(3),Get(4),Get(5),tipo);
    }

    // Recuperação segura de vínculo anterior: somente metadado gravado pela própria
    // plataforma, nunca por nome/e-mail, nem um acct_ informado pelo navegador.
    private async Task<string?> RecuperarContaAnterior(HttpClient client,int id)
    {
        var next="/v2/core/accounts?limit=20&applied_configurations%5B0%5D=merchant";
        var matches=new HashSet<string>(StringComparer.Ordinal);
        var live=Required("Stripe:SecretKey").Contains("_live_",StringComparison.Ordinal);
        for(var page=0;page<100;page++)
        {
            if(!next.StartsWith("/v2/core/accounts?",StringComparison.Ordinal))
                throw new InvalidOperationException("Paginação Stripe inválida.");
            using var response=await client.GetAsync("https://api.stripe.com"+next);
            if(!response.IsSuccessStatusCode)
                throw await StripeConnectConsultaException.Criar(response);
            using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            foreach(var item in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                if(!item.TryGetProperty("metadata",out var meta)||meta.ValueKind!=JsonValueKind.Object||
                   !meta.TryGetProperty("nexoelo_recebedor_id",out var owner)||owner.ValueKind!=JsonValueKind.String||
                   owner.GetString()!=id.ToString())continue;
                if(!item.TryGetProperty("livemode",out var modo)||modo.ValueKind!=(live?JsonValueKind.True:JsonValueKind.False))continue;
                var account=item.GetProperty("id").GetString();
                if(!string.IsNullOrWhiteSpace(account)&&account.StartsWith("acct_"))matches.Add(account);
            }
            if(matches.Count>1)throw new StripeConnectVinculoException();
            if(!doc.RootElement.TryGetProperty("next_page_url",out var pageUrl)||pageUrl.ValueKind==JsonValueKind.Null)
                return matches.SingleOrDefault();
            next=pageUrl.GetString()??throw new InvalidOperationException("Paginação Stripe inválida.");
        }
        throw new InvalidOperationException("Não foi possível concluir a busca por contas anteriores.");
    }

    [HttpPost("conectar-stripe")]
    [Authorize(Roles = "EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> ConectarStripe([FromBody(EmptyBodyBehavior=Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] ConectarRequest? cadastro)
    {
        if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
        if(!ConnectHabilitado)return StatusCode(503,new {erro="Stripe Connect ainda não habilitado pela plataforma."});
        // Validar a URL antes de criar qualquer recurso na Stripe.
        _ = FrontendBaseUrl();
        await using var conn = await OpenAsync();
        var (_, accountId) = await LerConfig(conn,id);
        if (string.IsNullOrWhiteSpace(accountId))
        {
            // Accounts v2: novas plataformas não podem criar contas via POST /v1/accounts.
            // Cobrança direta com dashboard completo: a Stripe assume perdas, conforme a modalidade SaaS.
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                client.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", Required("Stripe:SecretKey"));
                client.DefaultRequestHeaders.Add("Stripe-Version", "2026-11-18.endive");

                if(cadastro?.AutorizaDados!=true)return BadRequest(new {erro="Autorize o uso dos dados cadastrais para configurar os recebimentos."});
                var anterior=await RecuperarContaAnterior(client,id);
                // A metadata identifica um candidato, mas não substitui a confirmação
                // administrativa do vínculo perdido. Nunca exponha sessões de uma
                // conta financeira com base apenas em um identificador remoto.
                if(anterior is not null)
                    return Conflict(new {erro="Encontramos uma conta Stripe anterior para este cadastro. O suporte precisa confirmar e restaurar o vínculo antes de continuar.",codigo="STRIPE_VINCULO_ANTERIOR"});
                {
                Dictionary<string,object> payload;
                try{payload=await DadosConnect(conn,id,cadastro.TipoPessoa);}
                catch(ArgumentException ex){return BadRequest(new {erro=ex.Message});}
                payload["dashboard"]="full";
                var capabilities=new Dictionary<string,object>{{"card_payments",new {requested=true}}};
                // Pix é solicitado pela API v1 após persistir a conta v2.
                payload["configuration"]=new {merchant=new {capabilities}};
                payload["defaults"]=new {responsibilities=new {fees_collector="stripe",losses_collector="stripe"}};
                payload["metadata"]=new Dictionary<string,string>{{"nexoelo_recebedor_id",id.ToString()}};
                using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v2/core/accounts")
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
                };
                request.Headers.Add("Idempotency-Key", "nexoelo-connect-direct-merchant-v2-" + id);
                using var response = await client.SendAsync(request);
                var json = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                {
                    string? stripeCode = null;
                    var camposInvalidos = new List<string>();
                    try
                    {
                        using var error = JsonDocument.Parse(json);
                        var item = error.RootElement;
                        if (item.TryGetProperty("error", out var nested)
                            && nested.ValueKind == JsonValueKind.Object) item = nested;
                        if (item.TryGetProperty("code", out var code)) stripeCode = code.GetString();
                        if (item.TryGetProperty("invalid_fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var field in fields.EnumerateArray())
                            {
                                if (field.ValueKind != JsonValueKind.Object) continue;
                                var name = field.TryGetProperty("field", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                                var reason = field.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(name))
                                    camposInvalidos.Add(name!);
                            }
                        }
                    }
                    catch (JsonException) { /* Resposta externa sem JSON válido. */ }

                    var requestId = response.Headers.TryGetValues("Request-Id", out var requestIds)
                        ? requestIds.FirstOrDefault() : null;
                    _logger.LogError("Stripe Accounts v2 recusou criação do recebedor {RecebedorId}. HTTP {Status}, código {StripeCode}, campos {CamposInvalidos}, request ID {StripeRequestId}",
                        id, (int)response.StatusCode, stripeCode, string.Join(" | ", camposInvalidos), requestId);
                    return StatusCode(StatusCodes.Status422UnprocessableEntity, new
                    {
                        erro = stripeCode == "account_creation_losses_collector_unavailable"
                            ? "A Stripe rejeitou a responsabilidade por perdas da plataforma. Confirme que o deploy usa cobranças diretas e a configuração losses_collector: stripe."
                            : stripeCode == "invalid_fields"
                                ? "A Stripe identificou campos inválidos na criação da conta recebedora."
                                : "A Stripe não autorizou a criação da conta recebedora. Verifique os requisitos da plataforma Stripe Connect no ambiente selecionado.",
                        codigo = stripeCode ?? "stripe_connect_account_v2_error",
                        camposInvalidos,
                        stripeRequestId = requestId
                    });
                }

                using var createdAccount = JsonDocument.Parse(json);
                if (!createdAccount.RootElement.TryGetProperty("id", out var accountElement)
                    || string.IsNullOrWhiteSpace(accountElement.GetString()))
                    throw new InvalidOperationException("Stripe Accounts v2 retornou resposta sem ID da conta.");

                accountId = accountElement.GetString();
                }
            }
            catch (StripeConnectConsultaException ex)
            {
                _logger.LogWarning("Stripe listagem de contas recusada. Recebedor {Id}; HTTP {Status}; código {Codigo}; request {RequestId}", id,ex.Status,ex.Codigo,ex.RequestId);
                var mensagem=ex.Codigo switch
                {
                    "accounts_v2_access_blocked" or "non_connect_platform_accounts_v2_access_blocked" => "A Stripe não habilitou Accounts v2 para esta conta da plataforma. Confira a ativação do Connect no mesmo ambiente da chave Stripe.",
                    "kyc_access_not_allowed_for_account_list" => "A chave Stripe não tem permissão para consultar contas conectadas. Confira as permissões da chave existente.",
                    _ when ex.Status==401 => "A Stripe recusou a chave de API. Confira Stripe__SecretKey no Render.",
                    _ when ex.Status==403 => "A Stripe não autorizou a consulta de contas conectadas. Confira as permissões da plataforma Connect.",
                    _ => "A Stripe recusou a consulta de contas anteriores. A criação foi bloqueada para evitar duplicidade."
                };
                return StatusCode(ex.Status==429||ex.Status>=500?503:422,new {erro=mensagem,codigo=ex.Codigo,httpStripe=ex.Status,stripeRequestId=ex.RequestId,etapa="listar_contas_connect"});
            }
            catch (StripeConnectVinculoException)
            {return Conflict(new {erro="Há mais de uma conta Stripe vinculada ao seu cadastro. Solicite conciliação antes de continuar.",codigo="STRIPE_VINCULO_DUPLICADO"});}
            catch (Exception ex) when(ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                _logger.LogWarning("Falha de comunicação com Stripe Accounts v2 para {RecebedorId}: {Tipo}", id,ex.GetType().Name);
                return StatusCode(StatusCodes.Status502BadGateway,
                    new { erro = "Não foi possível comunicar com a Stripe para criar a conta recebedora." });
            }

            await using var update = new NpgsqlCommand(@"
                INSERT INTO CONFIGURACOES_PAGAMENTO_STRIPE(USUARIO_FK,STRIPE_CONNECTED_ACCOUNT_ID)
                VALUES(@id,@conta)
                ON CONFLICT(USUARIO_FK) DO UPDATE SET
                 STRIPE_CONNECTED_ACCOUNT_ID = COALESCE(CONFIGURACOES_PAGAMENTO_STRIPE.STRIPE_CONNECTED_ACCOUNT_ID,
                                                         EXCLUDED.STRIPE_CONNECTED_ACCOUNT_ID),
                 ATUALIZADO_EM = NOW()", conn);
            update.Parameters.AddWithValue("id",id);
            update.Parameters.AddWithValue("conta",accountId);
            await update.ExecuteNonQueryAsync();
            // Se houve conexão simultânea, considerar sempre a conta já persistida.
            (_,accountId) = await LerConfig(conn,id);
            // Falha de Pix não desfaz o cadastro nem bloqueia cartões.
            if(!string.IsNullOrWhiteSpace(accountId)&&_config.GetValue<bool>("PagamentoAgendamento:SolicitarPix",true))
            {
                try{await ConsultarOuSolicitarPix(accountId,true);}
                catch(Exception ex) when(ex is StripeConnectConsultaException or HttpRequestException or JsonException or TaskCanceledException)
                {_logger.LogWarning("Solicitação Pix inicial não concluída: {Tipo}",ex.GetType().Name);}
            }
        }
        return Ok(new { contaStripe=accountId });
    }

    [HttpPost("sessao-connect")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> SessaoConnect()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(!ConnectHabilitado)return StatusCode(503,new {erro="Stripe Connect não habilitado."});
        await using var conn=await OpenAsync();
        var (_,accountId)=await LerConfig(conn,id);
        if(string.IsNullOrWhiteSpace(accountId))return Conflict(new {erro="Crie a conta recebedora primeiro."});
        var publishable=Required("PagamentoAgendamento:StripePublishableKey");
        if(!publishable.StartsWith("pk_"))return StatusCode(503,new {erro="Chave pública Stripe inválida."});
        using var client=new HttpClient {Timeout=TimeSpan.FromSeconds(30)};
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",Required("Stripe:SecretKey"));
        using var response=await client.PostAsync("https://api.stripe.com/v1/account_sessions",new FormUrlEncodedContent(new Dictionary<string,string>{
            ["account"]=accountId,
            ["components[account_onboarding][enabled]"]="true",
            ["components[account_management][enabled]"]="true",
            ["components[notification_banner][enabled]"]="true",
            ["components[balances][enabled]"]="true",
            ["components[payouts][enabled]"]="true",
            ["components[payments][enabled]"]="true"
        }));
        if(!response.IsSuccessStatusCode)return StatusCode(422,new {erro="A Stripe não autorizou os componentes incorporados. Confira a configuração Connect."});
        using var doc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Response.Headers.CacheControl="no-store";
        return Ok(new {clientSecret=doc.RootElement.GetProperty("client_secret").GetString(),publishableKey=publishable});
    }

    [HttpPost("link-onboarding-stripe")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> LinkOnboardingStripe()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(!ConnectHabilitado)return StatusCode(503,new {erro="Stripe Connect não habilitado."});
        var frontend=FrontendBaseUrl();
        await using var conn=await OpenAsync();
        var (_,accountId)=await LerConfig(conn,id);
        if(string.IsNullOrWhiteSpace(accountId))return Conflict(new {erro="Crie a conta recebedora primeiro."});
        var basePath = User.IsInRole("EMPRESA") ? "/empresa/pagamentos" : "/autonomo/pagamentos";
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", Required("Stripe:SecretKey"));
            client.DefaultRequestHeaders.Add("Stripe-Version", "2026-11-18.endive");
            var payload = new
            {
                account = accountId,
                use_case = new
                {
                    type = "account_onboarding",
                    account_onboarding = new
                    {
                        // Desde 2026-09-30.endive a Stripe determina as configurações de onboarding.
                        collection_options = new { fields = "currently_due", future_requirements = "omit" },
                        refresh_url = frontend + basePath + "?stripe=renovar",
                        return_url = frontend + basePath + "?stripe=retorno"
                    }
                }
            };
            using var response = await client.PostAsync("https://api.stripe.com/v2/core/account_links",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"));
            var json = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                string? code = null;
                var camposInvalidos = new List<string>();
                try
                {
                    using var error = JsonDocument.Parse(json);
                    var node = error.RootElement;
                    if (node.TryGetProperty("error", out var nested) && nested.ValueKind == JsonValueKind.Object)
                        node = nested;
                    if (node.TryGetProperty("code", out var value)) code = value.GetString();
                    if (node.TryGetProperty("invalid_fields", out var fields) && fields.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var field in fields.EnumerateArray())
                        {
                            if (field.ValueKind != JsonValueKind.Object) continue;
                            var name = field.TryGetProperty("field", out var n) && n.ValueKind == JsonValueKind.String
                                ? n.GetString() : null;
                            var reason = field.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                                ? m.GetString() : null;
                            if (!string.IsNullOrWhiteSpace(name))
                                camposInvalidos.Add(name!);
                        }
                    }
                }
                catch (JsonException) { }
                var requestId = response.Headers.TryGetValues("Request-Id", out var requestIds)
                    ? requestIds.FirstOrDefault() : null;
                _logger.LogError(
                    "Stripe recusou onboarding v2 de {RecebedorId}. HTTP {Status}, código {StripeCode}, campos inválidos {InvalidFields}, request ID {StripeRequestId}",
                    id, (int)response.StatusCode, code, string.Join(" | ", camposInvalidos), requestId);
                return StatusCode(StatusCodes.Status422UnprocessableEntity, new
                {
                    erro = code == "invalid_fields"
                        ? "A Stripe rejeitou parâmetros do link de cadastro da conta recebedora."
                        : "A Stripe recusou o cadastro da conta recebedora. Consulte o código e o request ID.",
                    codigo = code ?? "stripe_onboarding_v2_error",
                    camposInvalidos,
                    stripeRequestId = requestId
                });
            }
            using var result = JsonDocument.Parse(json);
            var link = result.RootElement.ValueKind == JsonValueKind.Object &&
                result.RootElement.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                ? url.GetString() : null;
            Response.Headers.CacheControl = "no-store";
            if (!StripeOnboardingUrl.TentarValidar(link, out var destino, out var motivo))
            {
                // Nunca registrar o link de uso único, sua query ou fragmento.
                var requestId = response.Headers.TryGetValues("Request-Id", out var values) ? values.FirstOrDefault() : null;
                var host = Uri.TryCreate(link, UriKind.Absolute, out var uri) ? uri.IdnHost : null;
                _logger.LogWarning("Link Stripe onboarding inválido. Recebedor {Id}; motivo {Motivo}; host {Host}; Stripe request {RequestId}", id, motivo, host, requestId);
                return StatusCode(502, new { erro = "A Stripe não retornou um link seguro de cadastro.", codigo = motivo, stripeRequestId = requestId });
            }
            return Ok(new { url = destino!.AbsoluteUri });
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Erro de rede ao iniciar onboarding Stripe Connect de {RecebedorId}", id);
            return StatusCode(StatusCodes.Status502BadGateway,
                new { erro = "Falha de comunicação com a Stripe ao iniciar o cadastro." });
        }
    }

    private async Task<Cobranca?> LerCobranca(NpgsqlConnection conn, int agendamentoId)
    {
        await using var cmd = new NpgsqlCommand(@"
            SELECT A.ID_AGENDAMENTO, S.USUARIO_FK, C.USUARIO_FK,
                   COALESCE((SELECT SUM(SV.VALOR_SERVICO)
                     FROM AGENDAMENTO_SERVICOS APS
                     JOIN SERVICOS SV ON SV.ID_SERVICO=APS.SERVICO_FK
                     WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO), S.VALOR_SERVICO),
                   A.STATUS_AGENDAMENTO,
                   COALESCE(CP.MODALIDADE,'PRESENCIAL'),CP.STRIPE_CONNECTED_ACCOUNT_ID
              FROM AGENDAMENTOS A
              JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
              JOIN CLIENTES C ON C.ID_CLIENTE=A.CLIENTE_FK
              LEFT JOIN CONFIGURACOES_PAGAMENTO_STRIPE CP ON CP.USUARIO_FK=S.USUARIO_FK
             WHERE A.ID_AGENDAMENTO=@id",conn);
        cmd.Parameters.AddWithValue("id",agendamentoId);
        await using var rd=await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        return new Cobranca(rd.GetInt32(0),rd.GetInt32(1),rd.GetInt32(2),rd.GetDecimal(3),
            rd.GetString(4),rd.GetString(5),rd.IsDBNull(6)?null:rd.GetString(6));
    }

    private static long Centavos(decimal valor) => checked((long)decimal.Round(valor*100,0,MidpointRounding.AwayFromZero));

    // Tarifa de processamento estimada para cartão nacional: 3,99% + R$ 0,39.
    // Permite atualizar a precificação sem alterar assinaturas ou valores de serviços.
    // É obrigatório conferir as tarifas reais contratadas no Stripe antes da produção.
    private int TarifaPercentualBps() => int.TryParse(_config["PagamentoAgendamento:TarifaCartaoBps"], out var bps)
        && bps >= 0 && bps < 10000 ? bps : 399;
    private long TarifaFixaCentavos() => long.TryParse(_config["PagamentoAgendamento:TarifaCartaoFixaCentavos"], out var valor)
        && valor >= 0 ? valor : 39;

    private int TarifaPixBps()=>int.TryParse(_config["PagamentoAgendamento:TarifaPixBps"],out var bps)&&bps>=0&&bps<10000?bps:119;
    private (long Total, long Tarifa) CalcularCobrancaOnline(long valorServico,string meio)
    {
        if (valorServico <= 0) throw new ArgumentOutOfRangeException(nameof(valorServico));
        // Arredonda para cima: o valor transferido ao prestador nunca é reduzido.
        var total = checked((long)decimal.Ceiling(
            (valorServico + (meio=="PIX"?0:TarifaFixaCentavos())) * 10000m / (10000 - (meio=="PIX"?TarifaPixBps():TarifaPercentualBps()))));
        return (total, total - valorServico);
    }
    private static bool Aberto(Cobranca pedido) => pedido.StatusAgendamento.Trim().Equals("AGENDADO",StringComparison.OrdinalIgnoreCase);

    [HttpGet("agendamento/{id:int}")]
    [Authorize(Roles="CLIENTE,EMPRESA,AUTONOMO")]
    public async Task<IActionResult> ConsultarPagamento(int id)
    {
        if (!User.TryGetUsuarioId(out var userId)) return Unauthorized();
        await using var conn=await OpenAsync();
        var agendamento=await LerCobranca(conn,id);
        if (agendamento is null) return NotFound();
        if (agendamento.ClienteId!=userId && agendamento.RecebedorId!=userId) return Forbid();
        await using var cmd=new NpgsqlCommand(@"
           SELECT METODO,STATUS,VALOR_CENTAVOS FROM PAGAMENTOS_AGENDAMENTO_ASAAS WHERE AGENDAMENTO_FK=@id",conn);
        cmd.Parameters.AddWithValue("id",id);
        await using var rd=await cmd.ExecuteReaderAsync();
        var concluido=agendamento.StatusAgendamento.Trim().Equals("CONCLUIDO",StringComparison.OrdinalIgnoreCase);
        if (!await rd.ReadAsync()) return Ok(new { status=concluido?"PAGO":"NAO_INICIADO",valor=agendamento.Valor });
        var metodo=rd.GetString(0);var status=rd.GetString(1);
        return Ok(new { metodo,status=concluido&&metodo=="PRESENCIAL"&&status=="PENDENTE"?"PAGO":status,valor=rd.GetInt64(2)/100m });
    }

    [HttpPost("agendamento/{id:int}/presencial")]
    [Authorize(Roles="CLIENTE")]
    public async Task<IActionResult> RegistrarPresencial(int id)
    {
        if (!User.TryGetUsuarioId(out var userId)) return Unauthorized();
        await using var conn=await OpenAsync();
        var a=await LerCobranca(conn,id);
        if (a is null) return NotFound();
        if (a.ClienteId != userId) return Forbid();
        if (!Aberto(a)) return Conflict(new {erro="Agendamento não está ativo."});
        if (a.Modalidade is not ("PRESENCIAL" or "AMBOS") && await ContaApta(a.ContaStripe))
            return Conflict(new {erro="O estabelecimento não aceita pagamento presencial."});
        await using var cmd=new NpgsqlCommand(@"
          INSERT INTO PAGAMENTOS_AGENDAMENTO_ASAAS
           (AGENDAMENTO_FK,RECEBEDOR_USUARIO_FK,CLIENTE_USUARIO_FK,VALOR_CENTAVOS,METODO,STATUS,PROVEDOR)
          VALUES(@a,@r,@c,@v,'PRESENCIAL','PENDENTE','PRESENCIAL')
          ON CONFLICT(AGENDAMENTO_FK) DO NOTHING",conn);
        cmd.Parameters.AddWithValue("a",id);
        cmd.Parameters.AddWithValue("r",a.RecebedorId);
        cmd.Parameters.AddWithValue("c",userId);
        cmd.Parameters.AddWithValue("v",Centavos(a.Valor));
        if(await cmd.ExecuteNonQueryAsync()==0)
            return Conflict(new {erro="Já existe uma modalidade de pagamento registrada para este agendamento."});
        return Ok(new {status="PENDENTE",metodo="PRESENCIAL"});
    }

    [HttpPost("agendamento/{id:int}/checkout")]
    [Authorize(Roles="CLIENTE")]
    public async Task<IActionResult> Checkout(int id,[FromBody(EmptyBodyBehavior=Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] CheckoutRequest? request)
    {
        if (!User.TryGetUsuarioId(out var userId)) return Unauthorized();
        await using var conn=await OpenAsync();
        var a=await LerCobranca(conn,id);
        if (a is null) return NotFound();
        if (a.ClienteId != userId) return Forbid();
        if (!Aberto(a)) return Conflict(new {erro="Agendamento não está ativo."});
        var cap=await Capacidades(a.ContaStripe);
        if (a.Modalidade is not ("ONLINE" or "AMBOS") || !(cap.Pix||cap.Cartao))
            return Conflict(new {erro="Pagamento online indisponível para este estabelecimento."});
        var valorServicoCentavos=Centavos(a.Valor);
        if(valorServicoCentavos<=0) return BadRequest(new {erro="Valor de cobrança inválido."});
        var meio=request?.Meio?.Trim().ToUpperInvariant()??(cap.Cartao?"CREDIT_CARD":"PIX");
        if(meio is not ("PIX" or "CREDIT_CARD") || (meio=="PIX"?!cap.Pix:!cap.Cartao))
            return Conflict(new {erro="Forma de pagamento não habilitada para este estabelecimento."});
        var (cents, tarifaCentavos)=CalcularCobrancaOnline(valorServicoCentavos,meio);
        IActionResult PrecoMudou()=>Conflict(new {erro="O valor do pagamento mudou. Confira o novo total.",codigo="TOTAL_ALTERADO",valorServico=valorServicoCentavos/100m,tarifa=tarifaCentavos/100m,total=cents/100m});

        await using var transaction=await conn.BeginTransactionAsync();
        // Impede checkouts concorrentes do mesmo agendamento.
        await using(var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(8741,@id)",conn,transaction))
        {
            lockCmd.Parameters.AddWithValue("id",id);
            await lockCmd.ExecuteNonQueryAsync();
        }
        // Revalida depois de adquirir o mesmo bloqueio usado no cancelamento.
        await using(var reserva=new NpgsqlCommand("SELECT STATUS_AGENDAMENTO FROM AGENDAMENTOS WHERE ID_AGENDAMENTO=@id FOR UPDATE",conn,transaction))
        {
            reserva.Parameters.AddWithValue("id",id);
            if((await reserva.ExecuteScalarAsync())?.ToString()!="AGENDADO")
                return Conflict(new {erro="Agendamento não está ativo."});
        }
        var tentativa = 0;
        await using(var existing = new NpgsqlCommand(@"
          SELECT STATUS,STRIPE_SESSION_ID,METODO,TENTATIVA,PROVEDOR,MEIO_ONLINE,VALOR_CENTAVOS,VALOR_SERVICO_CENTAVOS,STRIPE_CONTA_ID
          FROM PAGAMENTOS_AGENDAMENTO_ASAAS WHERE AGENDAMENTO_FK=@id FOR UPDATE",conn,transaction))
        {
            existing.Parameters.AddWithValue("id",id);
            await using var rd=await existing.ExecuteReaderAsync();
            if(await rd.ReadAsync())
            {
                var status=rd.GetString(0);
                var session=rd.IsDBNull(1)?null:rd.GetString(1);
                var metodo=rd.GetString(2);
                tentativa=rd.GetInt32(3);
                var provedor=rd.GetString(4);var meioAnterior=rd.IsDBNull(5)?null:rd.GetString(5);
                var totalAnterior=rd.GetInt64(6);var valorAnterior=rd.IsDBNull(7)?valorServicoCentavos:rd.GetInt64(7);
                var contaAnterior=rd.IsDBNull(8)?null:rd.GetString(8);
                await rd.CloseAsync();
                if(provedor!="STRIPE" || contaAnterior!=a.ContaStripe) return Conflict(new {erro="Pagamento anterior pertence a outro provedor ou conta. Solicite conciliação; não pague novamente."});
                if(status is "PAGO" or "REEMBOLSADO" or "ESTORNO_PENDENTE" or "ESTORNO_FALHOU" or "CANCELADO" || metodo!="ONLINE") return Conflict(new {erro="Pagamento já registrado."});
                if(!string.IsNullOrWhiteSpace(session))
                {
                    var existingSession=await new SessionService(StripeClient).GetAsync(session, null,
                        new RequestOptions { StripeAccount = a.ContaStripe });
                    if(existingSession.Status=="open" && !string.IsNullOrWhiteSpace(existingSession.Url) && (request?.Meio is null || meioAnterior==meio))
                    {
                        if(request?.TotalEsperadoCentavos is long confirmado && confirmado!=totalAnterior)
                            return Conflict(new {erro="Confira o total da cobrança existente.",codigo="TOTAL_ALTERADO",valorServico=valorAnterior/100m,tarifa=(totalAnterior-valorAnterior)/100m,total=totalAnterior/100m});
                        return Ok(new {url=existingSession.Url,valorServico=valorAnterior/100m,tarifa=(totalAnterior-valorAnterior)/100m,total=totalAnterior/100m});
                    }
                    // Sessões antigas sem a taxa visível não podem ser reutilizadas.
                    if(existingSession.Status=="open")
                    {
                        await new SessionService(StripeClient).ExpireAsync(session, null,
                            new RequestOptions { StripeAccount = a.ContaStripe });
                        existingSession.Status = "expired";
                    }
                    if(existingSession.Status != "expired" || existingSession.PaymentStatus == "paid")
                        return Conflict(new {erro="Aguardando a confirmação do pagamento anterior."});
                    tentativa++;
                    // A sessão antiga expirou e não pode mais receber pagamento.
                    await using var reset = new NpgsqlCommand(@"
                        UPDATE PAGAMENTOS_AGENDAMENTO_ASAAS SET STRIPE_SESSION_ID=NULL,
                            TENTATIVA=@tentativa,ATUALIZADO_EM=NOW()
                        WHERE AGENDAMENTO_FK=@id AND METODO='ONLINE' AND PROVEDOR='STRIPE' AND STATUS IN ('PENDENTE','FALHOU')",conn,transaction);
                    reset.Parameters.AddWithValue("tentativa",tentativa);
                    reset.Parameters.AddWithValue("id",id);
                    await reset.ExecuteNonQueryAsync();
                }
            }
            else await rd.CloseAsync();
        }

        if(request?.TotalEsperadoCentavos is long esperado && esperado!=cents)return PrecoMudou();
        var frontend=FrontendBaseUrl();
        // REST explícito: SDK instalado não expõe PaymentMethodTypes.
        var form=new Dictionary<string,string>{
            ["mode"]="payment",["success_url"]=frontend+"/cliente-final/home?pagamento=retorno",
            ["cancel_url"]=frontend+"/cliente-final/home?pagamento=cancelado",
            ["client_reference_id"]=id.ToString(),["metadata[agendamento_id]"]=id.ToString(),
            ["metadata[recebedor_id]"]=a.RecebedorId.ToString(),
            ["payment_method_types[0]"]=meio=="PIX"?"pix":"card",
            ["line_items[0][quantity]"]="1",["line_items[0][price_data][currency]"]="brl",
            ["line_items[0][price_data][unit_amount]"]=valorServicoCentavos.ToString(),
            ["line_items[0][price_data][product_data][name]"]="Serviços do agendamento #"+id
        };
        if(tarifaCentavos>0){
            form["line_items[1][quantity]"]="1";form["line_items[1][price_data][currency]"]="brl";
            form["line_items[1][price_data][unit_amount]"]=tarifaCentavos.ToString();
            form["line_items[1][price_data][product_data][name]"]="Tarifa de processamento Stripe";
        }
        using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(30)};
        http.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",Required("Stripe:SecretKey"));
        using var req=new HttpRequestMessage(HttpMethod.Post,"https://api.stripe.com/v1/checkout/sessions"){Content=new FormUrlEncodedContent(form)};
        req.Headers.Add("Stripe-Account",a.ContaStripe!);
        req.Headers.Add("Idempotency-Key","nexoelo-agendamento-checkout-direct-"+id+"-"+tentativa);
        using var response=await http.SendAsync(req);
        if(!response.IsSuccessStatusCode){
            _logger.LogWarning("Checkout Stripe recusado: {Status}",(int)response.StatusCode);
            return StatusCode(502,new {erro="A Stripe não confirmou a criação da cobrança. Tente novamente com os mesmos dados."});
        }
        using var checkoutDoc=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var checkoutId=checkoutDoc.RootElement.GetProperty("id").GetString()!;
        var checkoutUrl=checkoutDoc.RootElement.GetProperty("url").GetString()!;
        await using(var insert=new NpgsqlCommand(@"
          INSERT INTO PAGAMENTOS_AGENDAMENTO_ASAAS
           (AGENDAMENTO_FK,RECEBEDOR_USUARIO_FK,CLIENTE_USUARIO_FK,VALOR_CENTAVOS,VALOR_SERVICO_CENTAVOS,METODO,STATUS,STRIPE_SESSION_ID,PROVEDOR,MEIO_ONLINE,STRIPE_CONTA_ID)
          VALUES(@a,@r,@c,@v,@servico,'ONLINE','PENDENTE',@session,'STRIPE',@meio,@conta)
          ON CONFLICT(AGENDAMENTO_FK) DO UPDATE SET
           STRIPE_SESSION_ID=EXCLUDED.STRIPE_SESSION_ID, VALOR_CENTAVOS=EXCLUDED.VALOR_CENTAVOS, VALOR_SERVICO_CENTAVOS=EXCLUDED.VALOR_SERVICO_CENTAVOS, MEIO_ONLINE=EXCLUDED.MEIO_ONLINE, STATUS=EXCLUDED.STATUS,
           ATUALIZADO_EM=NOW()
          WHERE PAGAMENTOS_AGENDAMENTO_ASAAS.METODO='ONLINE'
            AND PAGAMENTOS_AGENDAMENTO_ASAAS.STATUS IN ('PENDENTE','FALHOU') AND PAGAMENTOS_AGENDAMENTO_ASAAS.PROVEDOR='STRIPE'
            AND PAGAMENTOS_AGENDAMENTO_ASAAS.STRIPE_SESSION_ID IS NULL",conn,transaction))
        {
            insert.Parameters.AddWithValue("a",id);
            insert.Parameters.AddWithValue("r",a.RecebedorId);
            insert.Parameters.AddWithValue("c",userId);
            insert.Parameters.AddWithValue("v",cents);
            insert.Parameters.AddWithValue("session",checkoutId);
            insert.Parameters.AddWithValue("servico",valorServicoCentavos);insert.Parameters.AddWithValue("meio",meio);insert.Parameters.AddWithValue("conta",a.ContaStripe!);
            if(await insert.ExecuteNonQueryAsync()!=1)
                return Conflict(new {erro="Outro pagamento já foi registrado."});
        }
        await transaction.CommitAsync();
        return Ok(new {url=checkoutUrl, valorServico=valorServicoCentavos/100m, tarifa=tarifaCentavos/100m, total=cents/100m});
    }

    [HttpGet("pendentes")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> ListarPendentes()
    {
        if(!User.TryGetUsuarioId(out var recebedor)) return Unauthorized();
        await using var conn=await OpenAsync();
        await using var cmd=new NpgsqlCommand(@"
          SELECT P.AGENDAMENTO_FK, P.VALOR_CENTAVOS, A.DATA_AGENDAMENTO,
                 U.NOME_USUARIO AS CLIENTE
          FROM PAGAMENTOS_AGENDAMENTO_ASAAS P
          JOIN AGENDAMENTOS A ON A.ID_AGENDAMENTO=P.AGENDAMENTO_FK
          JOIN USUARIOS U ON U.ID_USUARIO=P.CLIENTE_USUARIO_FK
          WHERE P.RECEBEDOR_USUARIO_FK=@id AND P.METODO='PRESENCIAL'
            AND P.STATUS='PENDENTE' AND A.STATUS_AGENDAMENTO='AGENDADO'
          ORDER BY A.DATA_AGENDAMENTO DESC LIMIT 100",conn);
        cmd.Parameters.AddWithValue("id",recebedor);
        var itens=new List<object>();
        await using var rd=await cmd.ExecuteReaderAsync();
        while(await rd.ReadAsync())
            itens.Add(new { AgendamentoId=rd.GetInt32(0), Valor=rd.GetInt64(1)/100m,
                DataAgendamento=rd.GetDateTime(2), Cliente=rd.GetString(3)});
        return Ok(itens);
    }

    [HttpPatch("agendamento/{id:int}/confirmar-presencial")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> ConfirmarPresencial(int id)
    {
        if(!User.TryGetUsuarioId(out var recebedor)) return Unauthorized();
        await using var conn=await OpenAsync();
        // Apenas o recebedor associado à reserva pode confirmar o dinheiro em espécie,
        // PIX ou cartão presencialmente. Nenhuma operação Stripe é executada aqui.
        await using var cmd=new NpgsqlCommand(@"
          UPDATE PAGAMENTOS_AGENDAMENTO_ASAAS P SET STATUS='PAGO',ATUALIZADO_EM=NOW()
          FROM AGENDAMENTOS A
          WHERE P.AGENDAMENTO_FK=@id AND A.ID_AGENDAMENTO=P.AGENDAMENTO_FK
            AND P.RECEBEDOR_USUARIO_FK=@recebedor
            AND P.METODO='PRESENCIAL' AND P.STATUS='PENDENTE'
            AND A.STATUS_AGENDAMENTO <> 'CANCELADO'",conn);
        cmd.Parameters.AddWithValue("id",id);
        cmd.Parameters.AddWithValue("recebedor",recebedor);
        return await cmd.ExecuteNonQueryAsync() == 1 ? NoContent() :
            Conflict(new {erro="Pagamento não encontrado ou já confirmado."});
    }

    // Endpoint exclusivo para eventos dos estabelecimentos (Connected accounts).
    // No Stripe Workbench, criar destino do tipo "Connected accounts" com signing secret próprio.
    [HttpPost("webhook-connect")]
    [AllowAnonymous]
    public Task<IActionResult> WebhookConnect() =>
        ProcessarWebhook(Required("PagamentoAgendamento:ConnectWebhookSecret"), true);

    private async Task<IActionResult> ProcessarWebhook(string webhookSecret, bool conectado)
    {
        var signature=Request.Headers["Stripe-Signature"].ToString();
        if(string.IsNullOrEmpty(signature)) return BadRequest();
        var json=await new StreamReader(Request.Body).ReadToEndAsync();
        Event stripeEvent;
        try
        {
            stripeEvent=EventUtility.ConstructEvent(json,signature,webhookSecret);
        }
        catch(StripeException)
        {
            return BadRequest(new {erro="Assinatura do evento inválida."});
        }
        if(stripeEvent.Data.Object is not Session session || session.Mode!="payment")
            return Ok();
        // Rejeitar evento Connect recebido no endpoint da plataforma e vice-versa.
        if(conectado != !string.IsNullOrWhiteSpace(stripeEvent.Account))
            return BadRequest(new { erro = "Origem do evento Stripe inválida." });
        if(stripeEvent.Type is not ("checkout.session.completed" or
              "checkout.session.async_payment_succeeded" or "checkout.session.async_payment_failed" or "checkout.session.expired"))
            return Ok();
        if(!int.TryParse(session.ClientReferenceId,out var agendamentoId))
            return Ok();
        var paid=session.PaymentStatus=="paid" ||
            stripeEvent.Type=="checkout.session.async_payment_succeeded";
        var failed=stripeEvent.Type is "checkout.session.async_payment_failed" or "checkout.session.expired";
        if(!paid && !failed) return Ok();
        await using var conn=await OpenAsync();
        // A conta que processou a cobrança deve ser exatamente a conta do prestador.
        if (conectado)
        {
            await using var accountCheck = new NpgsqlCommand(@"
                SELECT EXISTS (
                  SELECT 1 FROM PAGAMENTOS_AGENDAMENTO_ASAAS P
                  WHERE P.AGENDAMENTO_FK=@agendamento AND P.STRIPE_SESSION_ID=@session
                    AND P.PROVEDOR='STRIPE' AND P.STRIPE_CONTA_ID=@account
                )", conn);
            accountCheck.Parameters.AddWithValue("agendamento", agendamentoId);
            accountCheck.Parameters.AddWithValue("session", session.Id);
            accountCheck.Parameters.AddWithValue("account", stripeEvent.Account!);
            if (!(bool)(await accountCheck.ExecuteScalarAsync() ?? false)) return Conflict();
        }
        await using var tx=await conn.BeginTransactionAsync();
        await using(var processed=new NpgsqlCommand(@"
          INSERT INTO PAGAMENTOS_STRIPE_WEBHOOKS(EVENT_ID) VALUES(@id)
          ON CONFLICT DO NOTHING",conn,tx))
        {
            processed.Parameters.AddWithValue("id",stripeEvent.Id);
            if(await processed.ExecuteNonQueryAsync()==0) return Ok();
        }
        await using(var update=new NpgsqlCommand(@"
          UPDATE PAGAMENTOS_AGENDAMENTO_ASAAS SET
            STATUS=CASE WHEN @pago AND STRIPE_CANCELAMENTO_SOLICITADO_EM IS NOT NULL THEN 'ESTORNO_PENDENTE'
                        WHEN @pago THEN 'PAGO' ELSE 'FALHOU' END,
            STRIPE_PAYMENT_INTENT_ID=@intent,
            ATUALIZADO_EM=NOW()
          WHERE AGENDAMENTO_FK=@agendamento
            AND STRIPE_SESSION_ID=@session
            AND PROVEDOR='STRIPE' AND STRIPE_CONTA_ID=@conta AND METODO='ONLINE'
            AND (STATUS='PENDENTE' OR (@pago AND STATUS='FALHOU') OR
                 (@pago AND STATUS='CANCELADO' AND STRIPE_CANCELAMENTO_SOLICITADO_EM IS NOT NULL))
            AND VALOR_CENTAVOS=@valor",conn,tx))
        {
            update.Parameters.AddWithValue("pago",paid);
            update.Parameters.AddWithValue("conta",stripeEvent.Account!);
            update.Parameters.AddWithValue("intent",(object?)session.PaymentIntentId ?? DBNull.Value);
            update.Parameters.AddWithValue("agendamento",agendamentoId);
            update.Parameters.AddWithValue("session",session.Id);
            update.Parameters.AddWithValue("valor",session.AmountTotal ?? 0L);
            var updated=await update.ExecuteNonQueryAsync();
            if(updated!=1)
                _logger.LogWarning("Evento Stripe sem pagamento pendente correspondente. EventId={EventId}",stripeEvent.Id);
        }
        await tx.CommitAsync();
        return Ok();
    }
}
