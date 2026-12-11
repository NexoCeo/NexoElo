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
public sealed class PagamentosAgendamentoController : ControllerBase
{
    private readonly IConfiguration _config;
    private readonly ILogger<PagamentosAgendamentoController> _logger;
    private readonly string _connectionString;
    private AsaasAgendamentos Asaas => new(_config);

    public PagamentosAgendamentoController(IConfiguration config, ILogger<PagamentosAgendamentoController> logger)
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

    [HttpGet("configuracao/{recebedorId:int}")]
    [AllowAnonymous]
    public async Task<IActionResult> ConfiguracaoPublica(int recebedorId)
    {
        await using var conn=await OpenAsync();
        if(!await RecebedorAutorizado(conn,recebedorId)) return NotFound();
        var conta=await LerConfig(conn,recebedorId);
        var online=conta.Modalidade is "ONLINE" or "AMBOS" && await ContaApta(conta,recebedorId);
        if(!online)return Ok(new ConfiguracaoPagamentoResponse(conta.Modalidade,false,false));
        var tarifas=await ConsultarTarifas(conta,recebedorId);
        if(tarifas is null)return Ok(new ConfiguracaoPagamentoResponse(conta.Modalidade,false,true));
        return Ok(new ConfiguracaoPagamentoResponse(conta.Modalidade,true,true,null,tarifas.CartaoBps,tarifas.CartaoFixa,tarifas.PixFixa,
            TarifaPixBps:tarifas.PixBps,TarifaPixMinimaCentavos:tarifas.PixMinima,TarifaPixMaximaCentavos:tarifas.PixMaxima));
    }

    [HttpGet("minha-configuracao")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public Task<IActionResult> MinhaConfiguracao()=>ConsultarMinhaConta(false);

    [HttpPost("minha-configuracao")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public Task<IActionResult> SincronizarMinhaConfiguracao()=>ConsultarMinhaConta(true);

    private async Task<IActionResult> ConsultarMinhaConta(bool simular)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        await using var conn=await OpenAsync();
        var conta=await LerConfig(conn,id);
        if(!await RecebedorAutorizado(conn,id))return Forbid();
        var (apta,diagnostico)=await ConsultarConta(conta,id,simular);
        return Ok(new ConfiguracaoPagamentoResponse(conta.Modalidade,apta && conta.Modalidade is "ONLINE" or "AMBOS",
            apta,conta.Id,TarifaPercentualBps(),TarifaFixaCentavos(),TarifaPixCentavos(),diagnostico));
    }

    [HttpPut("minha-configuracao")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> SalvarConfiguracao([FromBody] ModoPagamentoRequest request)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        var modo=request.Modalidade?.Trim().ToUpperInvariant();
        if(modo is not ("PRESENCIAL" or "ONLINE" or "AMBOS")) return BadRequest(new {erro="Modalidade inválida."});
        Conta conta;
        await using(var conn=await OpenAsync())
        {
            if(!await RecebedorAutorizado(conn,id))return Forbid();
            conta=await LerConfig(conn,id);
        }
        // Uma única consulta ao Asaas; falha na aprovação não impede optar pelo presencial.
        var (apta,diagnostico)=await ConsultarConta(conta,id);
        if(modo!="PRESENCIAL" && !apta)
            return Conflict(new {erro=diagnostico?.Mensagem??"Conclua a aprovação da conta Asaas antes de aceitar pagamentos online.",diagnostico});

        await using var persistencia=await OpenAsync();
        await using var cmd=new NpgsqlCommand(@"INSERT INTO configuracoes_pagamento_asaas(usuario_fk,modalidade)
            VALUES(@id,@modo) ON CONFLICT(usuario_fk) DO UPDATE SET modalidade=EXCLUDED.modalidade,atualizado_em=NOW()
            RETURNING modalidade,asaas_account_id,asaas_key_cipher,ambiente",persistencia);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("modo",modo!);
        string modalidadeSalva;
        string? contaSalva;
        bool mesmaConta;
        await using(var rd=await cmd.ExecuteReaderAsync())
        {
            if(!await rd.ReadAsync())return StatusCode(503,new {erro="Não foi possível confirmar a modalidade salva."});
            modalidadeSalva=rd.GetString(0);
            contaSalva=rd.IsDBNull(1)?null:rd.GetString(1);
            mesmaConta=conta.Id==contaSalva && conta.Chave==(rd.IsDBNull(2)?null:rd.GetString(2))
                && conta.Ambiente==(rd.IsDBNull(3)?null:rd.GetString(3));
        }
        // Nunca atribuir a aprovação de uma credencial anterior a outra conta.
        if(!mesmaConta)
        {
            apta=false;
            diagnostico=new("CONTA_ALTERADA","A conta recebedora mudou durante o salvamento. Atualize a situação cadastral.");
        }
        return Ok(new ConfiguracaoPagamentoResponse(modalidadeSalva,apta && modalidadeSalva is "ONLINE" or "AMBOS",
            apta,contaSalva,TarifaPercentualBps(),TarifaFixaCentavos(),TarifaPixCentavos(),diagnostico));
    }

    // Somente o titular autenticado consulta os próprios dados. Nunca usar ID recebido do navegador.
    [HttpGet("dados-cadastrais")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> DadosCadastrais([FromServices] IGeocodingService geocoding)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        CadastroAsaas? dados=null;
        CoordenadasModel? coordenadas=null;
        try
        {
            await using(var conn=await OpenAsync())
            {
                if(!await RecebedorAutorizado(conn,id)) return Forbid();
                // O cadastro financeiro confirmado prevalece sobre o nome de exibição do perfil.
                await using(var saved=new NpgsqlCommand(@"SELECT dados_cipher FROM dados_cadastrais_asaas
                    WHERE usuario_fk=@id AND ambiente=@ambiente",conn))
                {
                    saved.Parameters.AddWithValue("id",id);
                    saved.Parameters.AddWithValue("ambiente",Asaas.Ambiente);
                    if(await saved.ExecuteScalarAsync() is string cipher)
                    {
                        dados=JsonSerializer.Deserialize<CadastroAsaas>(Asaas.Decifrar(cipher,id,"cadastro"));
                        if(dados is null) throw new InvalidOperationException("Cadastro inválido.");
                    }
                }
                if(dados is null)
                {
                    await using var perfil=new NpgsqlCommand(@"SELECT U.NOME_USUARIO,U.EMAIL_USUARIO,U.TELEFONE_USUARIO,U.CPF_CNPJ
                        FROM USUARIOS U
                        WHERE U.ID_USUARIO=@id AND U.TIPO_USUARIO IN ('EMPRESA','AUTONOMO')",conn);
                    perfil.Parameters.AddWithValue("id",id);
                    await using var rd=await perfil.ExecuteReaderAsync();
                    if(!await rd.ReadAsync())return NotFound();
                    string Valor(int i)=>rd.IsDBNull(i)?"":rd.GetString(i);
                    dados=new CadastroAsaas(Valor(0),Valor(1),Valor(3),"","",Valor(2),0,"","","","","");
                }

                if(EnderecoIncompleto(dados))
                {
                    // Usar exclusivamente as coordenadas do próprio titular, não da sessão ou do GPS atual.
                    await using var local=new NpgsqlCommand(@"SELECT LATITUDE,LONGITUDE FROM LOCALIZACAO_USUARIOS
                        WHERE USUARIO_FK=@id",conn);
                    local.Parameters.AddWithValue("id",id);
                    await using var rd=await local.ExecuteReaderAsync();
                    if(await rd.ReadAsync()&&!rd.IsDBNull(0)&&!rd.IsDBNull(1))
                        coordenadas=new CoordenadasModel {Latitude=rd.GetDecimal(0),Longitude=rd.GetDecimal(1)};
                }
            }
            // Não manter uma conexão do Neon aberta durante a consulta externa.
            if(coordenadas is not null && coordenadas.Latitude is >= -90 and <= 90 &&
                coordenadas.Longitude is >= -180 and <= 180 &&
                (coordenadas.Latitude!=0 || coordenadas.Longitude!=0))
            {
                try
                {
                    var endereco=await geocoding.ObterEnderecoAsync(coordenadas,HttpContext.RequestAborted);
                    dados=CompletarEndereco(dados,endereco);
                }
                catch(Exception ex) when(ex is GeocodingIndisponivelException or JsonException)
                {
                    // Manter o formulário disponível mesmo sem geocodificação.
                    _logger.LogWarning("Endereço cadastral indisponível para o recebedor {Id}.",id);
                }
            }
            return Ok(dados);
        }
        catch(Exception ex) when(ex is System.Security.Cryptography.CryptographicException or FormatException or JsonException or InvalidOperationException)
        {
            _logger.LogWarning("Não foi possível recuperar dados cadastrais Asaas do recebedor {Id}.",id);
            return StatusCode(503,new {erro="Não foi possível recuperar seus dados cadastrais. Consulte o suporte."});
        }
    }

    private static bool EnderecoIncompleto(CadastroAsaas dados) =>
        string.IsNullOrWhiteSpace(dados.Cep)||string.IsNullOrWhiteSpace(dados.Rua)||
        string.IsNullOrWhiteSpace(dados.Numero)||string.IsNullOrWhiteSpace(dados.Bairro);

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

    private static CadastroAsaas NormalizarCadastro(CadastroAsaas dados) => new(
        dados.Nome?.Trim()??"",dados.Email?.Trim()??"",dados.CpfCnpj?.Trim()??"",
        dados.Nascimento?.Trim()??"",dados.TipoEmpresa?.Trim()??"",dados.Celular?.Trim()??"",
        dados.RendaMensal,dados.Rua?.Trim()??"",dados.Numero?.Trim()??"",dados.Bairro?.Trim()??"",
        dados.Cep?.Trim()??"",dados.Complemento?.Trim()??"");

    private static bool CadastroDentroLimites(CadastroAsaas dados) =>
        dados.Nome.Length<=200 && dados.Email.Length<=254 && dados.CpfCnpj.Length<=32
        && (dados.Nascimento?.Length??0)<=10 && (dados.TipoEmpresa?.Length??0)<=32
        && dados.Celular.Length<=32 && dados.RendaMensal>=0 && dados.RendaMensal<=999999999999m
        && dados.Rua.Length<=200 && dados.Numero.Length<=32 && dados.Bairro.Length<=120
        && dados.Cep.Length<=16 && (dados.Complemento?.Length??0)<=200;

    private async Task<bool> PersistirCadastro(NpgsqlConnection conn,int id,CadastroAsaas dados)
    {
        // O rascunho é privado, cifrado e separado por ambiente. Não sobrescreve o perfil geral.
        // Não altera dados de uma conta já criada ou com criação em andamento.
        await using var tx=await conn.BeginTransactionAsync();
        await using(var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8742,@id)",conn,tx))
        {lockCmd.Parameters.AddWithValue("id",id);await lockCmd.ExecuteNonQueryAsync();}
        await using(var check=new NpgsqlCommand(@"SELECT EXISTS(SELECT 1 FROM configuracoes_pagamento_asaas
             WHERE usuario_fk=@id AND (asaas_account_id IS NOT NULL OR criando))",conn,tx))
        {
            check.Parameters.AddWithValue("id",id);
            if((bool)(await check.ExecuteScalarAsync()??false))return false;
        }
        await using var cmd=new NpgsqlCommand(@"INSERT INTO dados_cadastrais_asaas(usuario_fk,ambiente,dados_cipher)
            VALUES(@id,@ambiente,@dados) ON CONFLICT(usuario_fk,ambiente) DO UPDATE SET
            dados_cipher=EXCLUDED.dados_cipher,atualizado_em=NOW()",conn,tx);
        cmd.Parameters.AddWithValue("id",id);
        cmd.Parameters.AddWithValue("ambiente",Asaas.Ambiente);
        cmd.Parameters.AddWithValue("dados",Asaas.Cifrar(JsonSerializer.Serialize(dados),id,"cadastro"));
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();return true;
    }

    [HttpPut("dados-cadastrais")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> SalvarDadosCadastrais([FromBody] CadastroAsaas cadastro)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        cadastro=NormalizarCadastro(cadastro);
        if(!CadastroDentroLimites(cadastro))return BadRequest(new {erro="Confira os dados cadastrais informados."});
        await using var conn=await OpenAsync();
        if(!await RecebedorAutorizado(conn,id))return Forbid();
        if(!await PersistirCadastro(conn,id,cadastro))
            return Conflict(new {erro="A conta recebedora já foi criada ou está em processamento."});
        return NoContent();
    }

    [HttpPost("conectar-asaas")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> ConectarAsaas([FromBody] CadastroAsaas cadastro)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        if(!Asaas.Habilitado) return StatusCode(503,new {erro="Recebimentos Asaas ainda não configurados pela plataforma."});
        cadastro=NormalizarCadastro(cadastro);
        if(!CadastroDentroLimites(cadastro)) return BadRequest(new {erro="Confira os dados cadastrais informados."});
        var cpf=AsaasAgendamentos.Digitos(cadastro.CpfCnpj);
        var celular=AsaasAgendamentos.Digitos(cadastro.Celular);
        var cep=AsaasAgendamentos.Digitos(cadastro.Cep);
        if(cpf.Length is not (11 or 14) || celular.Length is not (10 or 11) || cep.Length!=8 ||
            cadastro.RendaMensal<=0 || string.IsNullOrWhiteSpace(cadastro.Nome) || string.IsNullOrWhiteSpace(cadastro.Email)
            || !System.Net.Mail.MailAddress.TryCreate(cadastro.Email,out _) ||
            string.IsNullOrWhiteSpace(cadastro.Rua) || string.IsNullOrWhiteSpace(cadastro.Numero) || string.IsNullOrWhiteSpace(cadastro.Bairro))
            return BadRequest(new {erro="Preencha os dados cadastrais obrigatórios."});
        if(cpf.Length==11 && (!DateOnly.TryParseExact(cadastro.Nascimento,"yyyy-MM-dd",out var nascimento) || nascimento>=DateOnly.FromDateTime(DateTime.UtcNow).AddYears(-18)))
            return BadRequest(new {erro="Informe a data de nascimento de um titular maior de idade."});
        if(cpf.Length==14 && cadastro.TipoEmpresa is not ("MEI" or "LIMITED" or "INDIVIDUAL" or "ASSOCIATION"))
            return BadRequest(new {erro="Selecione o tipo de empresa."});
        // Validar todos os segredos antes de criar um recurso externo.
        var webhookToken=Asaas.TokenWebhook(id);
        Asaas.ValidarCriptografia();
        var webhookUrl=Asaas.WebhookBase.TrimEnd('/')+"/api/pagamentos-agendamento/webhook-asaas/"+id;
        await using var conn=await OpenAsync();
        if(!await RecebedorAutorizado(conn,id))return Forbid();
        // Salva o cadastro completo e reserva a criação na mesma transação.
        await using(var tx=await conn.BeginTransactionAsync())
        {
        await using(var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8742,@id)",conn,tx))
        {lockCmd.Parameters.AddWithValue("id",id);await lockCmd.ExecuteNonQueryAsync();}
        await using(var reservar=new NpgsqlCommand(@"INSERT INTO configuracoes_pagamento_asaas(usuario_fk,criando,ambiente)
            VALUES(@id,true,@ambiente) ON CONFLICT(usuario_fk) DO UPDATE SET criando=true,ambiente=EXCLUDED.ambiente
            WHERE configuracoes_pagamento_asaas.asaas_account_id IS NULL AND NOT configuracoes_pagamento_asaas.criando
            RETURNING usuario_fk",conn,tx))
        {
            reservar.Parameters.AddWithValue("id",id);reservar.Parameters.AddWithValue("ambiente",Asaas.Ambiente);
            if(await reservar.ExecuteScalarAsync()==null)
                return Conflict(new {erro="Conta já cadastrada ou criação pendente. Consulte a situação; não crie outra conta."});
        }
        await using(var salvar=new NpgsqlCommand(@"INSERT INTO dados_cadastrais_asaas(usuario_fk,ambiente,dados_cipher)
            VALUES(@id,@ambiente,@dados) ON CONFLICT(usuario_fk,ambiente) DO UPDATE SET
            dados_cipher=EXCLUDED.dados_cipher,atualizado_em=NOW()",conn,tx))
        {
            salvar.Parameters.AddWithValue("id",id);
            salvar.Parameters.AddWithValue("ambiente",Asaas.Ambiente);
            salvar.Parameters.AddWithValue("dados",Asaas.Cifrar(JsonSerializer.Serialize(cadastro),id,"cadastro"));
            await salvar.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        }
        var payload=new Dictionary<string,object?> {
            ["name"]=cadastro.Nome.Trim(),["email"]=cadastro.Email.Trim(),["cpfCnpj"]=cpf,["mobilePhone"]=celular,
            ["incomeValue"]=cadastro.RendaMensal,["address"]=cadastro.Rua.Trim(),["addressNumber"]=cadastro.Numero.Trim(),
            ["province"]=cadastro.Bairro.Trim(),["postalCode"]=cep,["complement"]=cadastro.Complemento,
            ["webhooks"]=new[]{new {name="NexoElo pagamentos",url=webhookUrl,email=Asaas.EmailWebhook,
                enabled=true,interrupted=false,apiVersion=3,authToken=webhookToken,sendType="SEQUENTIALLY",
                events=new[]{"CHECKOUT_PAID","CHECKOUT_CANCELED","CHECKOUT_EXPIRED"}}}
        };
        if(cpf.Length==11) payload["birthDate"]=cadastro.Nascimento; else payload["companyType"]=cadastro.TipoEmpresa;
        try
        {
            var result=await Asaas.Chamar(HttpMethod.Post,"accounts",Asaas.ChavePai,payload);
            var account=AsaasAgendamentos.Texto(result,"id");
            var wallet=AsaasAgendamentos.Texto(result,"walletId");
            var key=AsaasAgendamentos.Texto(result,"apiKey");
            if(string.IsNullOrWhiteSpace(account)||string.IsNullOrWhiteSpace(wallet)||string.IsNullOrWhiteSpace(key))
                throw new InvalidOperationException("Resposta de criação Asaas incompleta.");
            await using var update=new NpgsqlCommand(@"UPDATE configuracoes_pagamento_asaas
                SET asaas_account_id=@conta,asaas_wallet_id=@wallet,asaas_key_cipher=@chave,criando=false,criada_em=NOW(),atualizado_em=NOW()
                WHERE usuario_fk=@id AND criando AND asaas_account_id IS NULL",conn);
            update.Parameters.AddWithValue("id",id);update.Parameters.AddWithValue("conta",account);
            update.Parameters.AddWithValue("wallet",wallet);update.Parameters.AddWithValue("chave",Asaas.Cifrar(key,id));
            if(await update.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Conta Asaas não persistida.");
            return Ok(new {contaAsaas=account});
        }
        catch(AsaasFalha ex) when(ex.Status is 400 or 401 or 403 or 422)
        {
            await using var reset=new NpgsqlCommand("UPDATE configuracoes_pagamento_asaas SET criando=false WHERE usuario_fk=@id AND asaas_account_id IS NULL",conn);
            reset.Parameters.AddWithValue("id",id);await reset.ExecuteNonQueryAsync();
            _logger.LogWarning("Asaas rejeitou criação de subconta {Id}: HTTP {Status}, código {Codigo}, motivo {Motivo}",id,ex.Status,ex.Codigo,ex.Detalhe);
            return StatusCode(422,new {erro=ex.Detalhe,httpAsaas=ex.Status,codigoAsaas=ex.Codigo,etapa="accounts"});
        }
        catch(Exception)
        {
            _logger.LogError("Criação Asaas com resultado incerto para recebedor {Id}. Requer conciliação antes de nova tentativa.",id);
            return StatusCode(503,new {erro="Criação pendente de confirmação. Não tente criar outra conta; contate o suporte."});
        }
    }

    [HttpGet("documentos-asaas")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    public async Task<IActionResult> DocumentosAsaas()
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        await using var conn=await OpenAsync();
        var conta=await LerConfig(conn,id);
        if(conta.Id==null || conta.Chave==null || conta.Ambiente!=Asaas.Ambiente) return Conflict(new {erro="Conta Asaas indisponível neste ambiente."});
        if(conta.CriadaEm.HasValue && DateTime.UtcNow-DateTime.SpecifyKind(conta.CriadaEm.Value,DateTimeKind.Utc)<TimeSpan.FromSeconds(15))
            return Conflict(new {erro="Aguarde a validação inicial do Asaas e consulte novamente."});
        try
        {
            var doc=await Asaas.Chamar(HttpMethod.Get,"myAccount/documents",Asaas.Decifrar(conta.Chave,id));
            var itens=doc.ValueKind==JsonValueKind.Array?doc:doc.TryGetProperty("data",out var data)?data:default;
            var documentos=new List<object>();
            if(itens.ValueKind==JsonValueKind.Array) foreach(var item in itens.EnumerateArray())
            {
                var url=AsaasAgendamentos.Texto(item,"onboardingUrl");
                var status=AsaasAgendamentos.Texto(item,"status");
                documentos.Add(new {id=AsaasAgendamentos.Texto(item,"id"),tipo=AsaasAgendamentos.Texto(item,"type"),status,
                    descricao=AsaasAgendamentos.Texto(item,"title")??AsaasAgendamentos.Texto(item,"description"),
                    url=AsaasAgendamentos.UrlSegura(url)?url:null,envioApi=_config.GetValue<bool>("Asaas:BaaSHabilitado")&&string.IsNullOrWhiteSpace(url)&&status is ("NOT_SENT" or "REJECTED")});
            }
            return Ok(documentos);
        }
        catch(AsaasFalha ex)
        {
            _logger.LogWarning("Asaas documentos recebedor {Id}: HTTP {Status}, código {Codigo}, motivo {Motivo}",id,ex.Status,ex.Codigo,ex.Detalhe);
            return StatusCode(503,new {erro=ex.Detalhe,httpAsaas=ex.Status,codigoAsaas=ex.Codigo,etapa="myAccount/documents"});
        }
        catch(Exception ex) when(ex is HttpRequestException or TaskCanceledException or InvalidOperationException or FormatException or JsonException or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogWarning("Asaas documentos recebedor {Id}: falha {Tipo}.",id,ex.GetType().Name);
            return StatusCode(503,new {erro="Não foi possível consultar os documentos Asaas.",etapa="myAccount/documents",codigo=ex.GetType().Name});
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
                   COALESCE(CP.MODALIDADE,'PRESENCIAL'),CP.ASAAS_ACCOUNT_ID
              FROM AGENDAMENTOS A
              JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
              JOIN CLIENTES C ON C.ID_CLIENTE=A.CLIENTE_FK
              LEFT JOIN CONFIGURACOES_PAGAMENTO_ASAAS CP ON CP.USUARIO_FK=S.USUARIO_FK
             WHERE A.ID_AGENDAMENTO=@id",conn);
        cmd.Parameters.AddWithValue("id",agendamentoId);
        await using var rd=await cmd.ExecuteReaderAsync();
        if (!await rd.ReadAsync()) return null;
        return new Cobranca(rd.GetInt32(0),rd.GetInt32(1),rd.GetInt32(2),rd.GetDecimal(3),
            rd.GetString(4),rd.GetString(5),rd.IsDBNull(6)?null:rd.GetString(6));
    }

    [HttpPost("documentos-asaas/{grupo}")]
    [Authorize(Roles="EMPRESA,AUTONOMO")]
    [TypeFilter(typeof(PagamentosPlanoFilter))]
    [RequestSizeLimit(11*1024*1024)]
    public async Task<IActionResult> EnviarDocumentoAsaas(string grupo,[FromForm] IFormFile arquivo)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        if(!_config.GetValue<bool>("Asaas:BaaSHabilitado"))return Conflict(new {erro="Envio integrado de documentos depende da habilitação BaaS."});
        if(!Guid.TryParse(grupo,out _) || arquivo is null || arquivo.Length<5 || arquivo.Length>10*1024*1024)
            return BadRequest(new {erro="Selecione um arquivo JPG, PNG ou PDF de até 10 MB."});
        await using var stream=arquivo.OpenReadStream();
        var header=new byte[8];var n=await stream.ReadAsync(header);
        var mime=n>=5&&header.AsSpan(0,5).SequenceEqual("%PDF-"u8)?"application/pdf":
            n>=3&&header[0]==255&&header[1]==216&&header[2]==255?"image/jpeg":
            n>=8&&header.AsSpan().SequenceEqual(new byte[]{137,80,78,71,13,10,26,10})?"image/png":null;
        if(mime is null)return BadRequest(new {erro="Formato de arquivo não permitido."});
        stream.Position=0;
        await using var conn=await OpenAsync();
        var conta=await LerConfig(conn,id);
        if(conta.Id is null||conta.Chave is null||conta.Ambiente!=Asaas.Ambiente)return Conflict(new {erro="Conta recebedora indisponível."});
        try
        {
            var key=Asaas.Decifrar(conta.Chave,id);
            var docs=await Asaas.Chamar(HttpMethod.Get,"myAccount/documents",key);
            var itens=docs.ValueKind==JsonValueKind.Array?docs:docs.TryGetProperty("data",out var data)?data:default;
            if(itens.ValueKind!=JsonValueKind.Array)return Conflict(new {erro="Não foi possível verificar os documentos pendentes."});
            var item=itens.EnumerateArray().FirstOrDefault(x=>AsaasAgendamentos.Texto(x,"id")==grupo);
            if(item.ValueKind!=JsonValueKind.Object)return NotFound();
            var tipo=AsaasAgendamentos.Texto(item,"type");
            var status=AsaasAgendamentos.Texto(item,"status");
            if(!string.IsNullOrWhiteSpace(AsaasAgendamentos.Texto(item,"onboardingUrl"))||status is not ("NOT_SENT" or "REJECTED")||string.IsNullOrWhiteSpace(tipo))
                return Conflict(new {erro="Este documento não está disponível para envio pela API. Siga o fluxo indicado pelo Asaas."});
            using var form=new MultipartFormDataContent();
            var file=new StreamContent(stream);
            file.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue(mime);
            form.Add(file,"documentFile",mime=="application/pdf"?"documento.pdf":mime=="image/png"?"documento.png":"documento.jpg");
            form.Add(new StringContent(tipo),"type");
            await Asaas.Chamar(HttpMethod.Post,"myAccount/documents/"+Uri.EscapeDataString(grupo),key,form);
            return NoContent();
        }
        catch(AsaasFalha ex){return StatusCode(422,new {erro=ex.Detalhe});}
        catch(Exception ex){_logger.LogWarning("Envio de documento Asaas {Id}: {Tipo}",id,ex.GetType().Name);return StatusCode(503,new {erro="Não foi possível confirmar o envio. Consulte a situação antes de reenviar."});}
    }

    private static long Centavos(decimal valor) => checked((long)decimal.Round(valor*100,0,MidpointRounding.AwayFromZero));

    private int TarifaPercentualBps() => int.TryParse(_config["Asaas:TarifaCartaoBps"],out var bps)&&bps>=0&&bps<10000?bps:299;
    private long TarifaFixaCentavos() => long.TryParse(_config["Asaas:TarifaCartaoFixaCentavos"],out var v)&&v>=0?v:49;
    private long TarifaPixCentavos() => long.TryParse(_config["Asaas:TarifaPixCentavos"],out var v)&&v>=0?v:199;
    private async Task<AsaasTarifas?> ConsultarTarifas(Conta conta,int id)
    {
        try {return AsaasTarifas.Ler(await Asaas.Chamar(HttpMethod.Get,"myAccount/fees/",Asaas.Decifrar(conta.Chave!,id)),DateTimeOffset.UtcNow);}
        catch(Exception ex) { _logger.LogWarning("Tarifas Asaas indisponíveis para {Id}: {Tipo}",id,ex.GetType().Name); return null; }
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
        var concluido = string.Equals(agendamento.StatusAgendamento, "CONCLUIDO", StringComparison.OrdinalIgnoreCase);
        if (!await rd.ReadAsync()) return Ok(new { status=concluido ? "PAGO" : "NAO_INICIADO",valor=agendamento.Valor });
        var metodo = rd.GetString(0);
        var statusRegistrado = rd.GetString(1);
        // An online checkout must still report the actual gateway status.
        return Ok(new { metodo,status=concluido && metodo=="PRESENCIAL" && statusRegistrado=="PENDENTE" ? "PAGO" : statusRegistrado,valor=rd.GetInt64(2)/100m });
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
        if (a.Modalidade is not ("PRESENCIAL" or "AMBOS"))
            return Conflict(new {erro="O estabelecimento não aceita pagamento presencial."});
        await using var cmd=new NpgsqlCommand(@"
          INSERT INTO PAGAMENTOS_AGENDAMENTO_ASAAS
           (AGENDAMENTO_FK,RECEBEDOR_USUARIO_FK,CLIENTE_USUARIO_FK,VALOR_CENTAVOS,METODO,STATUS)
          VALUES(@a,@r,@c,@v,'PRESENCIAL','PENDENTE')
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
        if(!User.TryGetUsuarioId(out var userId)) return Unauthorized();
        await using var conn=await OpenAsync();
        var a=await LerCobranca(conn,id);
        if(a is null) return NotFound();
        if(a.ClienteId!=userId) return Forbid();
        if(!Aberto(a)) return Conflict(new {erro="Agendamento não está ativo."});
        var conta=await LerConfig(conn,a.RecebedorId);
        if(a.Modalidade is not ("ONLINE" or "AMBOS") || !await ContaApta(conta,a.RecebedorId))
            return Conflict(new {erro="Pagamento online indisponível para este estabelecimento."});
        var valor=Centavos(a.Valor);
        if(valor<=0) return BadRequest(new {erro="Valor inválido."});
        var meio=request?.Meio?.Trim().ToUpperInvariant()??"CREDIT_CARD";
        if(meio is not ("PIX" or "CREDIT_CARD")) return BadRequest(new {erro="Forma de pagamento inválida."});
        var tarifas=await ConsultarTarifas(conta,a.RecebedorId);
        if(tarifas is null)return StatusCode(503,new {erro="Não foi possível consultar as tarifas Asaas. Tente novamente."});
        var (total,tarifa)=tarifas.Calcular(valor,meio);
        var referencia=Guid.NewGuid().ToString("N");
        var frontend=FrontendBaseUrl();
        var key=Asaas.Decifrar(conta.Chave!,a.RecebedorId);
        // Reserva durável antes do POST externo: falhas ambíguas não geram uma segunda cobrança.
        await using(var tx=await conn.BeginTransactionAsync())
        {
            await using(var lockCmd=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8741,@id)",conn,tx))
            {lockCmd.Parameters.AddWithValue("id",id);await lockCmd.ExecuteNonQueryAsync();}
            await using(var existing=new NpgsqlCommand(@"SELECT status,metodo,asaas_checkout_id,meio_online,valor_centavos,valor_servico_centavos,asaas_conta_id
                FROM pagamentos_agendamento_asaas WHERE agendamento_fk=@id FOR UPDATE",conn,tx))
            {
                existing.Parameters.AddWithValue("id",id);
                await using var rd=await existing.ExecuteReaderAsync();
                if(await rd.ReadAsync())
                {
                    var status=rd.GetString(0);var metodo=rd.GetString(1);var checkout=rd.IsDBNull(2)?null:rd.GetString(2);
                    var anterior=rd.IsDBNull(3)?null:rd.GetString(3);var totalAnterior=rd.GetInt64(4);
                    var valorAnterior=rd.IsDBNull(5)?valor:rd.GetInt64(5);var contaAnterior=rd.IsDBNull(6)?null:rd.GetString(6);
                    await rd.CloseAsync();
                    if(metodo!="ONLINE"||status is "PAGO" or "REEMBOLSADO"||contaAnterior!=conta.Id)
                        return Conflict(new {erro="Pagamento já registrado ou vinculado a outra conta."});
                    if(status=="PENDENTE")
                    {
                        if(checkout==null) return Conflict(new {erro="Checkout em conciliação. Não faça outro pagamento."});
                        if(request?.TotalEsperadoCentavos is long esperadoAnterior && esperadoAnterior!=totalAnterior)
                            return Conflict(new {erro="O total da cobrança existente é diferente do valor exibido. Confira o valor antes de pagar.",codigo="TOTAL_ALTERADO",valorServico=valorAnterior/100m,tarifa=(totalAnterior-valorAnterior)/100m,total=totalAnterior/100m});
                        return Ok(new {url=Asaas.LinkCheckout(checkout),valorServico=valorAnterior/100m,tarifa=(totalAnterior-valorAnterior)/100m,total=totalAnterior/100m});
                    }
                    if(status!="FALHOU") return Conflict(new {erro="Pagamento indisponível."});
                    meio=request?.Meio is null && anterior!=null?anterior:meio;
                    (total,tarifa)=tarifas.Calcular(valor,meio);
                }
            }
            if(request?.TotalEsperadoCentavos is long esperado && esperado!=total)
                return Conflict(new {erro="O valor ou a tarifa mudou. Confira o novo total antes de pagar.",codigo="TOTAL_ALTERADO",valorServico=valor/100m,tarifa=tarifa/100m,total=total/100m});
            await using var reserve=new NpgsqlCommand(@"INSERT INTO pagamentos_agendamento_asaas
                (agendamento_fk,recebedor_usuario_fk,cliente_usuario_fk,valor_centavos,valor_servico_centavos,metodo,status,meio_online,asaas_conta_id,referencia)
                VALUES(@id,@r,@c,@total,@valor,'ONLINE','PENDENTE',@meio,@conta,@ref)
                ON CONFLICT(agendamento_fk) DO UPDATE SET status='PENDENTE',asaas_checkout_id=NULL,referencia=EXCLUDED.referencia,
                valor_centavos=EXCLUDED.valor_centavos,valor_servico_centavos=EXCLUDED.valor_servico_centavos,meio_online=EXCLUDED.meio_online,atualizado_em=NOW()
                WHERE pagamentos_agendamento_asaas.metodo='ONLINE' AND pagamentos_agendamento_asaas.status='FALHOU'",conn,tx);
            reserve.Parameters.AddWithValue("id",id);reserve.Parameters.AddWithValue("r",a.RecebedorId);reserve.Parameters.AddWithValue("c",userId);
            reserve.Parameters.AddWithValue("total",total);reserve.Parameters.AddWithValue("valor",valor);reserve.Parameters.AddWithValue("meio",meio);
            reserve.Parameters.AddWithValue("conta",conta.Id!);reserve.Parameters.AddWithValue("ref",referencia);
            if(await reserve.ExecuteNonQueryAsync()!=1) return Conflict(new {erro="Já existe um pagamento."});
            await tx.CommitAsync();
        }
        try
        {
            var itens=new List<object>{new {name="Serviços do agendamento #"+id,description="Atendimento agendado",quantity=1,value=valor/100m}};
            if(tarifa>0) itens.Add(new {name="Tarifa de processamento Asaas",description="Repasse da tarifa estimada do meio de pagamento selecionado",quantity=1,value=tarifa/100m});
            var payload=new {billingTypes=new[]{meio},chargeTypes=new[]{"DETACHED"},minutesToExpire=30,externalReference=referencia,
                callback=new {successUrl=frontend+"/cliente-final/home?pagamento=retorno",cancelUrl=frontend+"/cliente-final/home?pagamento=cancelado",
                    expiredUrl=frontend+"/cliente-final/home?pagamento=expirado"},items=itens};
            var result=await Asaas.Chamar(HttpMethod.Post,"checkouts",key,payload);
            var checkout=AsaasAgendamentos.Texto(result,"id");
            if(string.IsNullOrWhiteSpace(checkout)) throw new InvalidOperationException("Checkout Asaas sem ID.");
            await using var update=new NpgsqlCommand(@"UPDATE pagamentos_agendamento_asaas SET asaas_checkout_id=@checkout,atualizado_em=NOW()
                WHERE agendamento_fk=@id AND referencia=@ref AND status='PENDENTE' AND asaas_checkout_id IS NULL",conn);
            update.Parameters.AddWithValue("checkout",checkout);update.Parameters.AddWithValue("id",id);update.Parameters.AddWithValue("ref",referencia);
            if(await update.ExecuteNonQueryAsync()!=1) throw new InvalidOperationException("Checkout não persistido.");
            return Ok(new {url=Asaas.LinkCheckout(checkout),valorServico=valor/100m,tarifa=tarifa/100m,total=total/100m});
        }
        catch(AsaasFalha ex) when(ex.Status is 400 or 401 or 403 or 422)
        {
            await using var reset=new NpgsqlCommand("UPDATE pagamentos_agendamento_asaas SET status='FALHOU' WHERE agendamento_fk=@id AND referencia=@ref AND asaas_checkout_id IS NULL",conn);
            reset.Parameters.AddWithValue("id",id);reset.Parameters.AddWithValue("ref",referencia);await reset.ExecuteNonQueryAsync();
            return StatusCode(422,new {erro="Asaas recusou a criação do checkout. Confira a habilitação do estabelecimento."});
        }
        catch(Exception)
        {
            _logger.LogError("Resultado incerto de checkout Asaas do agendamento {Id}.",id);
            return StatusCode(503,new {erro="Pagamento em conciliação. Não realize outra cobrança."});
        }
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
        // PIX ou cartão presencialmente. Nenhuma operação Asaas é executada aqui.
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
}
