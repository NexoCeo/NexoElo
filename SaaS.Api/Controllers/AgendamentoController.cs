using Npgsql;
using SaaS.Domain.Models;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Domain.Enums;
using SaaS.Domain.Exceptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using SaaS.Api.Hubs;
using SaaS.Api.Security;
using SaaS.Api.Services;

namespace SaaS.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AgendamentoController : ControllerBase
    {
        private readonly IAgendamentoRepository _agendamentoRepository;
        private readonly IVinculoRepository _vinculoRepository;
        private readonly IHubContext<AgendaHub> _agendaHub;
        private readonly ILogger<AgendamentoController> _logger;
        private readonly PlanoAcessoService? _planos;
        private readonly IUsuarioRepository? _usuarios;
        private readonly IConfiguration _configuration;

        public AgendamentoController(
            IAgendamentoRepository agendamentoRepository,
            IVinculoRepository vinculoRepository,
            IHubContext<AgendaHub> agendaHub,
            ILogger<AgendamentoController> logger,
            PlanoAcessoService? planos = null,
            IUsuarioRepository? usuarios = null, IConfiguration? configuration = null)
        {
            _agendamentoRepository = agendamentoRepository;
            _vinculoRepository = vinculoRepository;
            _agendaHub = agendaHub;
            _logger = logger;
            _planos = planos;
            _usuarios = usuarios;
            _configuration = configuration ?? new ConfigurationBuilder().Build();
        }

        // POST: api/Agendamento
        [HttpPost]
        [Authorize(Roles = "CLIENTE,EMPRESA,AUTONOMO,PROFISSIONAL")]
        public async Task<IActionResult> CriarAgendamento([FromBody] CreateAgendamentoModel criarAgendamento)
        {
            if (criarAgendamento == null)
                return BadRequest(new { erro = "Dados do agendamento invalidos." });

            if (criarAgendamento.ResponsavelId <= 0 ||
                (criarAgendamento.ServicoId <= 0 && (criarAgendamento.ServicoIds == null || criarAgendamento.ServicoIds.Count == 0)) ||
                criarAgendamento.DataAgendamento == default)
            {
                return BadRequest(new { erro = "Responsavel, servico, data e horario sao obrigatorios." });
            }

            if (!User.TryGetUsuarioId(out var clienteId))
                return Unauthorized();

            try
            {
                if (!User.IsInRole(nameof(TipoUsuario.CLIENTE)))
                {
                    if (User.IsInRole(nameof(TipoUsuario.PROFISSIONAL)))
                    {
                        var vinculo = await _vinculoRepository.ObterVinculoAtualDoProfissionalAsync(clienteId);
                        if (vinculo?.VinculoStatus != "APROVADO" ||
                            vinculo.EmpresaId != criarAgendamento.ResponsavelId ||
                            criarAgendamento.ProfissionalId != clienteId)
                            return Forbid();
                    }
                    else if (criarAgendamento.ResponsavelId != clienteId)
                        return Forbid();

                    if (criarAgendamento.ClienteId <= 0 || _usuarios == null)
                        return BadRequest(new { erro = "Selecione um cliente." });
                    var cliente = await _usuarios.ListarUsuarioPorId(criarAgendamento.ClienteId);
                    if (cliente?.TipoUsuario != TipoUsuario.CLIENTE)
                        return BadRequest(new { erro = "Cliente invalido." });
                    clienteId = cliente.Id;
                }

                var tipoUsuario = await _agendamentoRepository.ObterTipoUsuarioAsync(criarAgendamento.ResponsavelId);
                if (tipoUsuario == TipoUsuario.PROFISSIONAL)
                    return BadRequest(new { erro = "Profissional depende da empresa. Informe a empresa responsavel pelo agendamento." });

                if (tipoUsuario is not (TipoUsuario.EMPRESA or TipoUsuario.AUTONOMO))
                    return BadRequest(new { erro = "Apenas empresa ou autonomo podem receber agendamentos." });

                if (tipoUsuario == TipoUsuario.EMPRESA && criarAgendamento.ProfissionalId.GetValueOrDefault() <= 0)
                {
                    return BadRequest(new { erro = "Selecione um profissional vinculado a empresa." });
                }

                var atendimentos = criarAgendamento.Atendimentos is { Count: > 0 }
                    ? criarAgendamento.Atendimentos : null;
                var servicoIds = atendimentos != null
                    ? atendimentos.Select(item => item.ServicoId).ToList()
                    : criarAgendamento.ServicoIds is { Count: > 0 }
                        ? criarAgendamento.ServicoIds : new List<int> { criarAgendamento.ServicoId };
                if (servicoIds.Count == 0 || servicoIds.Count > 12 ||
                    servicoIds.Any(id => id <= 0) || servicoIds.Distinct().Count() != servicoIds.Count ||
                    (atendimentos != null && (tipoUsuario != TipoUsuario.EMPRESA ||
                        atendimentos.Any(item => item.ProfissionalId <= 0))))
                    return BadRequest(new { erro = "Selecione de 1 a 12 servicos validos vinculados a empresa." });

                if (_planos != null)
                {
                    if (!await _planos.RecursoAtivoAsync(criarAgendamento.ResponsavelId, "SERVICO", servicoIds[0]))
                        return Conflict(new { erro = "Este servico esta indisponivel no plano atual." });
                    foreach (var idServico in servicoIds.Skip(1))
                        if (!await _planos.RecursoAtivoAsync(criarAgendamento.ResponsavelId, "SERVICO", idServico))
                            return Conflict(new { erro = "Um dos servicos esta indisponivel no plano atual." });
                    if (tipoUsuario == TipoUsuario.EMPRESA)
                    {
                        var idsProfissionais = atendimentos?.Select(item => item.ProfissionalId).Distinct()
                            ?? new[] { criarAgendamento.ProfissionalId!.Value };
                        foreach (var idProfissional in idsProfissionais)
                            if (!await _planos.RecursoAtivoAsync(criarAgendamento.ResponsavelId, "PROFISSIONAL", idProfissional))
                                return Conflict(new { erro = "Um dos profissionais esta indisponivel no plano atual." });
                    }
                }

                var novoAgendamento = new AgendamentoModel
                {
                    ClienteId = clienteId,
                    ServicoId = servicoIds[0],
                    ServicoIds = servicoIds,
                    Atendimentos = atendimentos ?? new List<AtendimentoProfissionalModel>(),

                    DataAgendamento = criarAgendamento.DataAgendamento,
                    ProfissionalId = tipoUsuario == TipoUsuario.AUTONOMO
                        ? criarAgendamento.ResponsavelId
                        : criarAgendamento.ProfissionalId,
                    EmpresaId = tipoUsuario == TipoUsuario.EMPRESA ? criarAgendamento.ResponsavelId : (int?)null
                };

                var agendamentoCriado = await _agendamentoRepository.CriarAgendamentoAsync(novoAgendamento);
                if (User.IsInRole(nameof(TipoUsuario.CLIENTE)))
                {
                    try { await RegistrarNotificacoesClienteAsync(agendamentoCriado.Id); }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Falha ao registrar notificacoes do agendamento {AgendamentoId}", agendamentoCriado.Id);
                    }
                }
                try
                {
                    await NotificarAgendaAtualizada(
                        agendamentoCriado,
                        criarAgendamento.ResponsavelId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Agendamento {AgendamentoId} criado, mas a notificacao em tempo real falhou.",
                        agendamentoCriado.Id);
                }

                return Ok(agendamentoCriado);
            }
            catch (AgendamentoIndisponivelException ex)
            {
                return Conflict(new
                {
                    erro = ex.Message,
                    SugestaoDataAgendamento = ex.SugestaoDataAgendamento
                });
            }
            catch (RegraAgendamentoException ex)
            {
                return Conflict(new { erro = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Nao foi possivel criar o agendamento." });
            }
        }

        [HttpGet("clientes")]
        [Authorize(Roles = "EMPRESA,AUTONOMO,PROFISSIONAL")]
        public async Task<IActionResult> ListarClientes([FromQuery] string? busca = null)
        {
            if (!User.TryGetUsuarioId(out var usuarioId)) return Unauthorized();
            if (!await ProfissionalPodeAcessarAgenda(usuarioId)) return Forbid();
            // A listagem nunca deve retornar o cadastro global de clientes.
            var prestadorId = usuarioId;
            if (User.IsInRole(nameof(TipoUsuario.PROFISSIONAL)))
            {
                var vinculo = await _vinculoRepository.ObterVinculoAtualDoProfissionalAsync(usuarioId);
                if (vinculo?.VinculoStatus != "APROVADO") return Forbid();
                prestadorId = vinculo.EmpresaId;
            }
            var clientes = await _agendamentoRepository.ListarClientesDoPrestadorAsync(prestadorId, busca);
            return Ok(clientes.Select(c => new { c.Id, c.Nome }));
        }

        [HttpGet("horarios-disponiveis")]
        [AllowAnonymous]
        [EnableRateLimiting("public-read")]
        public async Task<IActionResult> ListarHorariosDisponiveis(
            [FromQuery] int responsavelId,
            [FromQuery] int? profissionalId,
            [FromQuery] int servicoId,
            [FromQuery] DateTime data,
            [FromQuery] int[]? servicoIds = null,
            [FromQuery] string? atendimentos = null)
        {
            if (responsavelId <= 0 || (servicoId <= 0 && (servicoIds == null || servicoIds.Length == 0)) || data == default)
                return BadRequest(new { erro = "Responsavel, servico e data sao obrigatorios." });

            try
            {
                List<AtendimentoProfissionalModel>? selecao = null;
                if (!string.IsNullOrWhiteSpace(atendimentos))
                {
                    try
                    {
                        selecao = System.Text.Json.JsonSerializer.Deserialize<List<AtendimentoProfissionalModel>>(
                            atendimentos, new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        return BadRequest(new { erro = "Selecao de profissionais invalida." });
                    }
                    if (selecao is not { Count: > 0 })
                        return BadRequest(new { erro = "Selecao de profissionais invalida." });
                }
                var ids = selecao != null ? selecao.Select(item => item.ServicoId).ToArray() :
                    servicoIds is { Length: > 0 } ? servicoIds : new[] { servicoId };
                if (selecao != null && selecao.Any(item => item.ProfissionalId <= 0))
                    return BadRequest(new { erro = "Profissional invalido." });
                if (ids.Length > 12 || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Length)
                    return BadRequest(new { erro = "Selecione de 1 a 12 servicos distintos." });
                if (_planos != null)
                {
                    foreach (var idServico in ids)
                        if (!await _planos.RecursoAtivoAsync(responsavelId,"SERVICO",idServico))
                            return Ok(Array.Empty<HorarioDisponivelModel>());
                    if (profissionalId.HasValue &&
                        !await _planos.RecursoAtivoAsync(responsavelId,"PROFISSIONAL",profissionalId.Value))
                        return Ok(Array.Empty<HorarioDisponivelModel>());
                }

                var horarios = await _agendamentoRepository.ListarHorariosDisponiveis(
                    responsavelId,
                    profissionalId,
                    ids[0],
                    data,
                    ids,
                    selecao);

                return Ok(horarios);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Nao foi possivel carregar os horarios disponiveis." });
            }
        }

        [HttpGet("agenda/{usuarioId:int}")]
        [Authorize]
        public async Task<IActionResult> ListarAgendaPorData(
            int usuarioId,
            [FromQuery] DateTime data,
            [FromQuery] int? profissionalId = null)
        {
            if (!User.EhProprioUsuario(usuarioId))
                return Forbid();

            if (!await ProfissionalPodeAcessarAgenda(usuarioId))
                return Forbid();

            if (data == default)
                return BadRequest(new { erro = "Informe uma data valida." });

            try
            {
                var agendamentos = profissionalId.HasValue
                    ? await _agendamentoRepository.ListarAgendamentosPorData(
                        usuarioId,
                        data,
                        profissionalId)
                    : await _agendamentoRepository.ListarAgendamentosPorData(usuarioId, data);

                return Ok(agendamentos);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (UnauthorizedAccessException)
            {
                return Forbid();
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Nao foi possivel carregar a agenda." });
            }
        }

        [HttpGet("agenda/{usuarioId:int}/periodo")]
        [Authorize]
        public async Task<IActionResult> ListarAgendaPorPeriodo(
            int usuarioId,
            [FromQuery] DateTime inicio,
            [FromQuery] DateTime fim,
            [FromQuery] int? profissionalId = null)
        {
            if (!User.EhProprioUsuario(usuarioId))
                return Forbid();

            if (!await ProfissionalPodeAcessarAgenda(usuarioId))
                return Forbid();

            try
            {
                var agendamentos = await _agendamentoRepository.ListarAgendamentosPorPeriodo(
                    usuarioId,
                    inicio,
                    fim,
                    profissionalId);
                return Ok(agendamentos);
            }
            catch (UnauthorizedAccessException)
            {
                return Forbid();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Nao foi possivel carregar o periodo da agenda." });
            }
        }

        // GET: api/agendamentos/dia?usuarioId=1&tipoUsuario=PROFISSIONAL
        [HttpGet("dia")]
        [Authorize]
        public async Task<IActionResult> ListarAgendamentosDoDia([FromQuery] int usuarioId)
        {
            if (!User.EhProprioUsuario(usuarioId))
                return Forbid();

            if (!await ProfissionalPodeAcessarAgenda(usuarioId))
                return Forbid();

            try
            {
                var agendamentos = await _agendamentoRepository.ListarAgendamentosDoDia(usuarioId);
                return Ok(agendamentos);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Nao foi possivel carregar os agendamentos." });
            }
        }

        [HttpGet("recorrencia-clientes")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> RecorrenciaClientes([FromQuery] int meses = 6, [FromQuery] int? profissionalId = null, [FromQuery] DateTimeOffset? inicioPeriodo = null, [FromQuery] DateTimeOffset? fimPeriodo = null)
        {
            if (!User.TryGetUsuarioId(out var usuarioId)) return Unauthorized();
            if (profissionalId is <= 0 || inicioPeriodo.HasValue != fimPeriodo.HasValue ||
                (!inicioPeriodo.HasValue && meses is not (3 or 6 or 12 or 24)) ||
                (inicioPeriodo.HasValue && fimPeriodo.HasValue && (fimPeriodo.Value <= inicioPeriodo.Value || (fimPeriodo.Value - inicioPeriodo.Value).TotalDays > 733)))
                return BadRequest(new { erro = "Periodo ou profissional invalido." });
            if (_planos == null) return StatusCode(503);
            var acesso = await _planos.ConsultarAsync(usuarioId);
            if (!acesso.AcessoAtivo || acesso.Plano is not ("GRATIS" or "AVANCADO")) return Forbid();
            if (User.IsInRole("AUTONOMO") && profissionalId.HasValue && profissionalId.Value != usuarioId)
                return Forbid();

            // Datas legadas sao gravadas em UTC. Janela movel ate o instante atual.
            var fim = DateTime.SpecifyKind(fimPeriodo?.UtcDateTime ?? DateTime.UtcNow, DateTimeKind.Unspecified);
            var inicio = inicioPeriodo.HasValue ? DateTime.SpecifyKind(inicioPeriodo.Value.UtcDateTime, DateTimeKind.Unspecified) : fim.AddMonths(-meses);
            const string sql = @"
                WITH atendimentos_base AS (
                    SELECT A.CLIENTE_FK, A.DATA_AGENDAMENTO,
                        LAG(A.DATA_AGENDAMENTO) OVER (
                            PARTITION BY A.CLIENTE_FK
                            ORDER BY A.DATA_AGENDAMENTO, A.ID_AGENDAMENTO
                        ) AS anterior
                    FROM AGENDAMENTOS A
                    JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
                    WHERE (S.USUARIO_FK = @UsuarioId OR A.PRESTADOR_FK = @UsuarioId)
                      AND A.STATUS_AGENDAMENTO = 'CONCLUIDO'
                      AND A.CLIENTE_FK IS NOT NULL
                      AND A.DATA_AGENDAMENTO < @Fim
                      AND (@ProfissionalId IS NULL OR A.PRESTADOR_FK = @ProfissionalId OR EXISTS (
                          SELECT 1 FROM AGENDAMENTO_SERVICOS APS
                          WHERE APS.AGENDAMENTO_FK = A.ID_AGENDAMENTO AND APS.PROFISSIONAL_FK = @ProfissionalId
                      ))
                ),
                recorrencia_agrupada AS (
                    SELECT CLIENTE_FK,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO < @Inicio) AS anteriores,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO >= @Inicio) AS atuais,
                        MAX(DATA_AGENDAMENTO) AS ultimo,
                        COALESCE(SUM(EXTRACT(EPOCH FROM (DATA_AGENDAMENTO - anterior)) / 86400.0)
                            FILTER (WHERE DATA_AGENDAMENTO >= @Inicio AND anterior IS NOT NULL), 0) AS dias_retorno,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO >= @Inicio AND anterior IS NOT NULL) AS retornos
                    FROM atendimentos_base
                    GROUP BY CLIENTE_FK
                )
                SELECT c.CLIENTE_FK, COALESCE(u.NOME_USUARIO, 'Cliente #' || c.CLIENTE_FK),
                       c.atuais, c.anteriores, c.ultimo,
                       CASE WHEN c.atuais >= 2 OR (c.atuais >= 1 AND c.anteriores >= 1) THEN 'recurring'
                            WHEN c.atuais = 1 AND c.anteriores = 0 THEN 'fresh'
                            ELSE 'inactive' END,
                       c.dias_retorno, c.retornos
                FROM recorrencia_agrupada c
                LEFT JOIN CLIENTES cl ON cl.ID_CLIENTE = c.CLIENTE_FK
                LEFT JOIN USUARIOS u ON u.ID_USUARIO = cl.USUARIO_FK
                ORDER BY c.ultimo DESC, c.CLIENTE_FK";
            await using var connection = new NpgsqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("UsuarioId", usuarioId);
            command.Parameters.AddWithValue("Inicio", inicio);
            command.Parameters.AddWithValue("Fim", fim);
            command.Parameters.Add("ProfissionalId", NpgsqlTypes.NpgsqlDbType.Integer).Value = (object?)profissionalId ?? DBNull.Value;
            await using var reader = await command.ExecuteReaderAsync();
            var groups = new Dictionary<string, List<object>> {
                ["recurring"] = new(), ["fresh"] = new(), ["inactive"] = new()
            };
            decimal diasRetorno = 0;
            long retornos = 0;
            while (await reader.ReadAsync())
            {
                diasRetorno += reader.GetDecimal(6);
                retornos += reader.GetInt64(7);
                groups[reader.GetString(5)].Add(new {
                    clienteId = reader.GetInt32(0), nome = reader.GetString(1),
                    atendimentosPeriodo = reader.GetInt64(2),
                    atendimentosAnteriores = reader.GetInt64(3),
                    ultimoAtendimento = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)
                });
            }
            var recurring = groups["recurring"].Count;
            var fresh = groups["fresh"].Count;
            var inactive = groups["inactive"].Count;
            var total = recurring + fresh + inactive;
            decimal Percent(long count) => total == 0 ? 0 : Math.Round(100m * count / total, 2);
            // Media ponderada por intervalo de retorno, nao por cliente.
            decimal? averageReturnDays = retornos > 0 ? Math.Round(diasRetorno / retornos, 1) : null;
            return Ok(new { recurring, fresh, inactive, total, averageReturnDays,
                recurringPercent = Percent(recurring), freshPercent = Percent(fresh), inactivePercent = Percent(inactive), clients = groups });
        }

        [HttpGet("historico/{usuarioId}")]
        [Authorize]
        public async Task<IActionResult> GetHistoricoAgendamentos(int usuarioId)
        {
            if (!User.EhProprioUsuario(usuarioId))
                return Forbid();

            if (!await ProfissionalPodeAcessarAgenda(usuarioId))
                return Forbid();

            try
            {
                var agendamentos = await _agendamentoRepository.ListarHistoricoAgendamentos(usuarioId);
                return Ok(agendamentos);
            }
            catch (Exception)
            {
                return StatusCode(500, new { mensagem = "Nao foi possivel buscar o historico de agendamentos." });
            }
        }

        [HttpPatch("{agendamentoId:int}/status")]
        [Authorize(Roles = nameof(TipoUsuario.CLIENTE) + "," + nameof(TipoUsuario.EMPRESA) + "," + nameof(TipoUsuario.AUTONOMO) + "," + nameof(TipoUsuario.PROFISSIONAL))]
        public async Task<IActionResult> AtualizarStatus(
            int agendamentoId,
            [FromBody] AtualizarStatusAgendamentoModel model)
        {
            if (!User.TryGetUsuarioId(out var usuarioId))
                return Unauthorized();

            if (model == null || string.IsNullOrWhiteSpace(model.Status))
                return BadRequest(new { erro = "Informe o novo status do agendamento." });

            try
            {
                var agendamento = await _agendamentoRepository.AtualizarStatusAsync(
                    agendamentoId,
                    usuarioId,
                    model.Status);

                var responsavelId = agendamento.EmpresaId ?? agendamento.ProfissionalId;
                if (agendamento.StatusAlterado &&
                    (agendamento.Status == "CONCLUIDO" || agendamento.Status == "CANCELADO"))
                {
                    try
                    {
                        await RegistrarNotificacoesMudancaStatusAsync(agendamento, usuarioId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "Falha ao registrar notificacoes da alteracao de status do agendamento {AgendamentoId}",
                            agendamento.Id);
                    }
                }
                try
                {
                    if (responsavelId.GetValueOrDefault() > 0)
                        await NotificarAgendaAtualizada(agendamento, responsavelId!.Value);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Agendamento {AgendamentoId} atualizado, mas a notificacao em tempo real falhou.",
                        agendamento.Id);
                }

                return Ok(agendamento);
            }
            catch (UnauthorizedAccessException)
            {
                return Forbid();
            }
            catch (RegraAgendamentoException ex)
            {
                return Conflict(new { erro = ex.Message });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Não foi possível atualizar o agendamento." });
            }
        }

        [HttpPatch("status/concluir-dia-atual")]
        [Authorize(Roles = nameof(TipoUsuario.EMPRESA) + "," + nameof(TipoUsuario.AUTONOMO))]
        public async Task<IActionResult> ConcluirAgendamentosDoDiaAtual()
        {
            if (!User.TryGetUsuarioId(out var usuarioId))
                return Unauthorized();

            try
            {
                var quantidade = await _agendamentoRepository.ConcluirAgendamentosDoDiaAsync(usuarioId);

                try
                {
                    await _agendaHub.Clients
                        .Group(AgendaHub.GrupoUsuario(usuarioId))
                        .SendAsync(AgendaHub.EventoAgendaAtualizada, new { });
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Os agendamentos do usuario {UsuarioId} foram concluidos, mas a notificacao em tempo real falhou.",
                        usuarioId);
                }

                return Ok(new { quantidade });
            }
            catch (UnauthorizedAccessException)
            {
                return Forbid();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { erro = ex.Message });
            }
            catch (Exception)
            {
                return StatusCode(500, new { erro = "Não foi possível concluir os agendamentos do dia." });
            }
        }


        private async Task RegistrarNotificacoesMudancaStatusAsync(AgendamentoModel agendamento, int autorId)
        {
            // Conclusao/cancelamento podem envolver diferentes profissionais.
            // Notificar a empresa e os participantes, exceto quem realizou a acao.
            // O banco deduplica o evento por agendamento, destinatario e status.
            const string sql = @"
                INSERT INTO NOTIFICACOES_AGENDAMENTO
                    (AGENDAMENTO_ID, DESTINATARIO_USUARIO_ID, TITULO, MENSAGEM,
                     DATA_AGENDAMENTO, EVENTO_TIPO)
                SELECT A.ID_AGENDAMENTO,
                       DESTINATARIOS.ID_USUARIO,
                       CASE WHEN @Status = 'CONCLUIDO'
                            THEN 'Agendamento concluído'
                            ELSE 'Agendamento cancelado' END,
                       AUTOR.NOME_USUARIO ||
                       CASE WHEN @Status = 'CANCELADO'
                            THEN ' cancelou o agendamento #'
                            ELSE ' alterou o agendamento #' END ||
                       A.ID_AGENDAMENTO::text || ' (' ||
                       COALESCE((
                           SELECT STRING_AGG(SV.NOME_SERVICO, ' + ' ORDER BY SV.ID_SERVICO)
                           FROM AGENDAMENTO_SERVICOS ATS
                           JOIN SERVICOS SV ON SV.ID_SERVICO = ATS.SERVICO_FK
                           WHERE ATS.AGENDAMENTO_FK = A.ID_AGENDAMENTO
                       ), S.NOME_SERVICO) ||
                       CASE WHEN @Status = 'CONCLUIDO'
                            THEN ') para concluído.'
                            ELSE ').' END,
                       A.DATA_AGENDAMENTO,
                       'STATUS_' || @Status
                FROM AGENDAMENTOS A
                JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
                JOIN USUARIOS AUTOR ON AUTOR.ID_USUARIO = @AutorId
                CROSS JOIN LATERAL (
                    SELECT S.USUARIO_FK AS ID_USUARIO
                    UNION
                    SELECT A.PRESTADOR_FK
                    UNION
                    SELECT APS.PROFISSIONAL_FK
                    FROM AGENDAMENTO_SERVICOS APS
                    WHERE APS.AGENDAMENTO_FK = A.ID_AGENDAMENTO
                      AND APS.PROFISSIONAL_FK IS NOT NULL
                ) DESTINATARIOS
                JOIN USUARIOS DESTINO ON DESTINO.ID_USUARIO = DESTINATARIOS.ID_USUARIO
                WHERE A.ID_AGENDAMENTO = @AgendamentoId
                  AND DESTINATARIOS.ID_USUARIO <> @AutorId
                  AND DESTINO.TIPO_USUARIO IN ('EMPRESA','AUTONOMO','PROFISSIONAL')
                ON CONFLICT (AGENDAMENTO_ID, DESTINATARIO_USUARIO_ID, EVENTO_TIPO)
                DO NOTHING";

            await using var connection = new NpgsqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@AgendamentoId", agendamento.Id);
            command.Parameters.AddWithValue("@AutorId", autorId);
            command.Parameters.AddWithValue("@Status", agendamento.Status);
            await command.ExecuteNonQueryAsync();
        }

        private async Task RegistrarNotificacoesClienteAsync(int agendamentoId)
        {
            // Apenas agendamentos criados por CLIENTE chegam aqui.
            // A empresa recebe uma notificacao e o profissional selecionado outra.
            // O autonomo recebe apenas uma; evita duplicidade via indice unico.
            const string sql = @"
                INSERT INTO NOTIFICACOES_AGENDAMENTO
                    (AGENDAMENTO_ID, DESTINATARIO_USUARIO_ID, TITULO, MENSAGEM, DATA_AGENDAMENTO)
                SELECT A.ID_AGENDAMENTO, destinatario.ID_USUARIO, 'Novo agendamento',
                    CU.NOME_USUARIO || ' agendou ' || S.NOME_SERVICO ||
                    CASE WHEN U.TIPO_USUARIO = 'EMPRESA' AND destinatario.ID_USUARIO = U.ID_USUARIO
                         THEN ' com ' || PU.NOME_USUARIO ELSE '' END ||
                    ' para ' || TO_CHAR(A.DATA_AGENDAMENTO, 'DD/MM/YYYY') ||
                    ' às ' || TO_CHAR(A.DATA_AGENDAMENTO, 'HH24:MI'),
                    A.DATA_AGENDAMENTO
                FROM AGENDAMENTOS A
                JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
                JOIN USUARIOS U ON U.ID_USUARIO = S.USUARIO_FK
                JOIN USUARIOS PU ON PU.ID_USUARIO = A.PRESTADOR_FK
                JOIN CLIENTES C ON C.ID_CLIENTE = A.CLIENTE_FK
                JOIN USUARIOS CU ON CU.ID_USUARIO = C.USUARIO_FK
                CROSS JOIN LATERAL (
                    SELECT U.ID_USUARIO
                    UNION
                    SELECT A.PRESTADOR_FK WHERE U.TIPO_USUARIO = 'EMPRESA'
                ) destinatario
                WHERE A.ID_AGENDAMENTO = @id
                ON CONFLICT (AGENDAMENTO_ID, DESTINATARIO_USUARIO_ID, EVENTO_TIPO) DO NOTHING";
            await using var con = new NpgsqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await con.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@id", agendamentoId);
            await cmd.ExecuteNonQueryAsync();
        }

        private async Task NotificarAgendaAtualizada(
            AgendamentoModel agendamento,
            int responsavelId)
        {
            var usuariosNotificados = new HashSet<int> { responsavelId };

            if (agendamento.ClienteId > 0)
                usuariosNotificados.Add(agendamento.ClienteId);

            if (agendamento.ProfissionalId.GetValueOrDefault() > 0)
                usuariosNotificados.Add(agendamento.ProfissionalId!.Value);

            foreach (var atendimento in agendamento.Atendimentos)
                if (atendimento.ProfissionalId > 0)
                    usuariosNotificados.Add(atendimento.ProfissionalId);

            foreach (var profissional in agendamento.Profissionais)
                if (profissional.Id > 0)
                    usuariosNotificados.Add(profissional.Id);

            var payload = new
            {
                agendamento.Id,
                Data = agendamento.DataAgendamento.ToString("yyyy-MM-dd")
            };

            foreach (var usuarioId in usuariosNotificados)
            {
                await _agendaHub.Clients
                    .Group(AgendaHub.GrupoUsuario(usuarioId))
                    .SendAsync(AgendaHub.EventoAgendaAtualizada, payload);
            }
        }

        private async Task<bool> ProfissionalPodeAcessarAgenda(int usuarioId)
        {
            return !User.IsInRole(nameof(TipoUsuario.PROFISSIONAL)) ||
                   await _vinculoRepository.PossuiVinculoAprovadoAsync(usuarioId);
        }
    }
}
