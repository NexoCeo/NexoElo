using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;
using SaaS.Api.Services;
using SaaS.Application.Interfaces.Services;
using SaaS.Application.Exceptions;
using SaaS.Domain.Models;
using System.Text.Json;

namespace SaaS.Api.Controllers;

/// <summary>Pagamentos de atendimentos. Não reutiliza nem altera o faturamento das assinaturas.</summary>
[ApiController]
[Route("api/pagamentos-agendamento")]
public sealed class AsaasLegadoController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly ILogger<AsaasLegadoController> _logger;
    private readonly string _connectionString;
    private AsaasAgendamentos Asaas => new(_config);

    public AsaasLegadoController(IConfiguration config, ILogger<AsaasLegadoController> logger)
    {
        _config = config;
        _logger = logger;
        _connectionString = config.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Banco de dados não configurado.");
    }

    public sealed record ModoPagamentoRequest(string Modalidade);
    public sealed record ConfiguracaoPagamentoResponse(string Modalidade, bool OnlineDisponivel,
        bool ContaConectada, string? ContaAsaas = null,
        int TarifaCartaoBps = 299, long TarifaCartaoFixaCentavos = 49, long TarifaPixCentavos = 199, DiagnosticoAsaas? Diagnostico = null,
        int TarifaPixBps = 0, long TarifaPixMinimaCentavos = 0, long? TarifaPixMaximaCentavos = null);
    public sealed record DiagnosticoAsaas(string Codigo,string Mensagem,string? Etapa=null,int? HttpAsaas=null,string? CodigoAsaas=null,SituacaoAsaas? Situacao=null);
    private sealed record Cobranca(int AgendamentoId, int RecebedorId, int ClienteId, decimal Valor,
        string StatusAgendamento, string Modalidade, string? ContaAsaas);

    private string FrontendBaseUrl()
    {
        // Reutiliza somente a origem pública do frontend já autorizada no CORS.
        // Nunca utilize diretamente uma origem fornecida pelo cliente (Origin/Referer),
        // pois as URLs de retorno são transmitidas ao Asaas.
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

    private sealed record Conta(string Modalidade, string? Id, string? Chave, string? Ambiente, bool Criando, DateTime? CriadaEm);
    public sealed record CadastroAsaas(string Nome, string Email, string CpfCnpj, string? Nascimento,
        string? TipoEmpresa, string Celular, decimal RendaMensal, string Rua, string Numero, string Bairro, string Cep, string? Complemento);
    public sealed record CheckoutRequest(string? Meio, long? TotalEsperadoCentavos = null);

    private async Task<Conta> LerConfig(NpgsqlConnection conn, int id)
    {
        await using var cmd = new NpgsqlCommand(@"SELECT modalidade, asaas_account_id, asaas_key_cipher,
            ambiente, criando, criada_em FROM configuracoes_pagamento_asaas WHERE usuario_fk=@id",conn);
        cmd.Parameters.AddWithValue("id",id);
        await using var rd=await cmd.ExecuteReaderAsync();
        if(!await rd.ReadAsync()) return new("PRESENCIAL",null,null,null,false,null);
        return new(rd.GetString(0),rd.IsDBNull(1)?null:rd.GetString(1),rd.IsDBNull(2)?null:rd.GetString(2),
            rd.IsDBNull(3)?null:rd.GetString(3),rd.GetBoolean(4),rd.IsDBNull(5)?null:rd.GetDateTime(5));
    }

    private async Task<(bool Apta,DiagnosticoAsaas? Diagnostico)> ConsultarConta(Conta conta,int id,bool simular=false)
    {
        if(conta.Id is null) return (false,new(conta.Criando?"CRIACAO_PENDENTE":"SEM_CONTA",conta.Criando?"Criação da conta em conciliação.":"Nenhuma conta recebedora cadastrada."));
        string etapa="configuracao";
        SituacaoAsaas? situacao=null;
        try
        {
            if(!Asaas.Habilitado) throw new InvalidOperationException("Asaas desabilitado.");
            if(conta.Ambiente!=Asaas.Ambiente)
            {
                _logger.LogWarning("Asaas recebedor {Id}: ambiente da subconta diferente do ambiente configurado.",id);
                return (false,new("AMBIENTE_DIVERGENTE","A conta pertence a outro ambiente do Asaas.",etapa));
            }
            if(string.IsNullOrWhiteSpace(conta.Chave))
            {
                _logger.LogWarning("Asaas recebedor {Id}: credencial da subconta ausente.",id);
                return (false,new("CREDENCIAL_AUSENTE","Credencial da subconta ausente. Contate o suporte.",etapa));
            }
            etapa="descriptografia";
            var chave=Asaas.Decifrar(conta.Chave,id);
            etapa="myAccount/status";
            situacao=SituacaoAsaas.Ler(await Asaas.Chamar(HttpMethod.Get,etapa,chave));
            // Somente a sincronização autenticada pode pedir aprovação simulada.
            // Nunca executar a simulação na leitura pública, checkout ou produção.
            if(simular && Asaas.SimulacaoSandbox && situacao.General is "PENDING" or "AWAITING_APPROVAL" or "REJECTED" or "NOT_APPROVED")
            {
                etapa="sandbox/myAccount/approve";
                await Asaas.Chamar(HttpMethod.Post,etapa,chave);
                _logger.LogInformation("Asaas Sandbox: solicitação de aprovação simulada aceita para recebedor {Id}.",id);
                etapa="myAccount/status";
                situacao=SituacaoAsaas.Ler(await Asaas.Chamar(HttpMethod.Get,etapa,chave));
            }
            _logger.LogInformation("Asaas recebedor {Id}: general={General}, commercialInfo={Commercial}, bankAccountInfo={Bank}, documentation={Docs}.",
                id,situacao.General,situacao.CommercialInfo,situacao.BankAccountInfo,situacao.Documentation);
            if(situacao.Aprovada)return (true,new("APPROVED","Conta aprovada pelo Asaas.",etapa,Situacao:situacao));
            if(situacao.General is null or "DESCONHECIDO")
            {
                _logger.LogWarning("Asaas recebedor {Id}: resposta de situação cadastral sem status geral reconhecido.",id);
                return (false,new("STATUS_INVALIDO","O Asaas retornou uma situação cadastral não reconhecida.",etapa,Situacao:situacao));
            }
            return (false,new("CADASTRO_PENDENTE","A aprovação geral ainda não foi confirmada pelo Asaas.",etapa,Situacao:situacao));
        }
        catch(AsaasFalha ex)
        {
            _logger.LogWarning("Asaas recebedor {Id}: etapa {Etapa}, HTTP {Status}, código {Codigo}, motivo {Motivo}.",id,etapa,ex.Status,ex.Codigo,ex.Detalhe);
            return (false,new("ASAAS_HTTP",ex.Detalhe,etapa,ex.Status,ex.Codigo,situacao));
        }
        catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            var codigo=ex switch {
                System.Security.Cryptography.CryptographicException or FormatException=>"CRIPTOGRAFIA",
                TaskCanceledException=>"TIMEOUT",
                HttpRequestException=>"FALHA_REDE",
                JsonException=>"RESPOSTA_INVALIDA",
                _=>"CONFIGURACAO"
            };
            var motivo=codigo switch {
                "CRIPTOGRAFIA"=>"Não foi possível descriptografar a chave da subconta. Verifique Asaas__EncryptionKey no Render.",
                "TIMEOUT"=>"O Asaas excedeu o tempo de resposta.",
                "FALHA_REDE"=>"Não foi possível comunicar com a API do Asaas.",
                "RESPOSTA_INVALIDA"=>"O Asaas retornou uma resposta inválida.",
                _=>"Configuração Asaas indisponível. Verifique as variáveis no Render."
            };
            _logger.LogWarning("Asaas recebedor {Id}: etapa {Etapa}, código {Codigo}, motivo {Motivo}, exceção {Tipo}.",id,etapa,codigo,motivo,ex.GetType().Name);
            return (false,new(codigo,motivo,etapa,Situacao:situacao));
        }
    }

    private async Task<bool> ContaApta(Conta conta,int id)=>(await ConsultarConta(conta,id)).Apta;

    [HttpPost("webhook-asaas/{recebedor:int}")]
    [AllowAnonymous]
    public async Task<IActionResult> WebhookAsaas(int recebedor,[FromBody] JsonElement evento)
    {
        if(!Asaas.ValidarToken(recebedor,Request.Headers["asaas-access-token"].ToString())) return Unauthorized();
        var tipo=AsaasAgendamentos.Texto(evento,"event");
        if(tipo is not ("CHECKOUT_PAID" or "CHECKOUT_CANCELED" or "CHECKOUT_EXPIRED")) return Ok();
        var eventId=AsaasAgendamentos.Texto(evento,"id");
        if(string.IsNullOrWhiteSpace(eventId)||!evento.TryGetProperty("account",out var account)||!evento.TryGetProperty("checkout",out var checkout)) return BadRequest();
        var accountId=AsaasAgendamentos.Texto(account,"id");var checkoutId=AsaasAgendamentos.Texto(checkout,"id");
        if(string.IsNullOrWhiteSpace(accountId)||string.IsNullOrWhiteSpace(checkoutId)) return BadRequest();
        await using var conn=await OpenAsync();
        var conta=await LerConfig(conn,recebedor);
        if(conta.Id!=accountId||conta.Ambiente!=Asaas.Ambiente) return Unauthorized();
        long? cents=AsaasAgendamentos.TotalCheckout(checkout);
        if(tipo=="CHECKOUT_PAID" && cents is null) return BadRequest();
        await using var tx=await conn.BeginTransactionAsync();
        await using(var processed=new NpgsqlCommand(@"INSERT INTO pagamentos_asaas_webhooks(event_id) VALUES(@id) ON CONFLICT DO NOTHING",conn,tx))
        {processed.Parameters.AddWithValue("id",eventId);if(await processed.ExecuteNonQueryAsync()==0)return Ok();}
        await using var update=new NpgsqlCommand(@"UPDATE pagamentos_agendamento_asaas SET
            status=CASE WHEN @pago THEN 'PAGO' ELSE 'FALHOU' END,atualizado_em=NOW()
            WHERE recebedor_usuario_fk=@r AND asaas_conta_id=@conta AND asaas_checkout_id=@checkout AND metodo='ONLINE'
            AND (status='PENDENTE' OR (@pago AND status='FALHOU')) AND (NOT @pago OR valor_centavos=@valor)",conn,tx);
        update.Parameters.AddWithValue("pago",tipo=="CHECKOUT_PAID");update.Parameters.AddWithValue("r",recebedor);
        update.Parameters.AddWithValue("conta",accountId);update.Parameters.AddWithValue("checkout",checkoutId);update.Parameters.AddWithValue("valor",cents??0);
        if(await update.ExecuteNonQueryAsync()==0)
        {
            await using var check=new NpgsqlCommand(@"SELECT status FROM pagamentos_agendamento_asaas WHERE recebedor_usuario_fk=@r
                AND asaas_conta_id=@conta AND asaas_checkout_id=@checkout",conn,tx);
            check.Parameters.AddWithValue("r",recebedor);check.Parameters.AddWithValue("conta",accountId);check.Parameters.AddWithValue("checkout",checkoutId);
            var status=await check.ExecuteScalarAsync() as string;
            // Retentar eventos ainda não conciliados; nunca substituir PAGO por expiração/cancelamento.
            if(status!="PAGO") return Conflict();
        }
        await tx.CommitAsync();return Ok();
    }
    [NonAction]
    public static CadastroAsaas CompletarEndereco(CadastroAsaas dados,EnderecoGeocodificadoModel? endereco)
    {
        if(endereco is null || !string.Equals(endereco.CodigoPais,"BR",StringComparison.OrdinalIgnoreCase))return dados;
        // Não substituir dados já preenchidos ou inventar endereço/número.
        static string Preencher(string? atual,string? sugestao,int limite) =>
            !string.IsNullOrWhiteSpace(atual)?atual:
            !string.IsNullOrWhiteSpace(sugestao)&&sugestao.Trim().Length<=limite?sugestao.Trim():"";
        var cep=AsaasAgendamentos.Digitos(endereco.Cep);
        return dados with {
            Cep=Preencher(dados.Cep,cep.Length==8?cep:null,16),
            Rua=Preencher(dados.Rua,endereco.Logradouro,200),
            Numero=Preencher(dados.Numero,endereco.Numero,32),
            Bairro=Preencher(dados.Bairro,endereco.Bairro,120)
        };
    }

}
