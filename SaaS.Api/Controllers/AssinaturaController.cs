using SaaS.Domain.Models;
using SaaS.Domain.Enums;
using SaaS.Domain.Rules;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Application.Interfaces.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SaaS.Api.Security;
using SaaS.Api.Services;
using Stripe;
using Npgsql;
using SaaS.Domain.Exceptions;

namespace SaaS.Api.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    public class AssinaturaController : ControllerBase
    {
        private readonly IAssinaturaRepository _assinaturaRepository;
        private readonly IStripePaymentService _stripePaymentService;
        private readonly PlanoAcessoService _planos;
        private readonly ILogger<AssinaturaController> _logger;

        public AssinaturaController(
            IAssinaturaRepository assinaturaRepository,
            IStripePaymentService stripePaymentService,
            PlanoAcessoService planos,
            ILogger<AssinaturaController> logger)
        {
            _assinaturaRepository = assinaturaRepository;
            _stripePaymentService = stripePaymentService;
            _planos = planos;
            _logger = logger;
        }

        [HttpGet("{id}")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> ObterStatus(int id)
        {
            if (!User.EhProprioUsuario(id))
                return Forbid();

            var assinatura = await _assinaturaRepository.ObterAssinaturaUsuario(id);
            if (assinatura == null)
                return NotFound("Usuario nao encontrado");

            var acesso = await _planos.ConsultarAsync(id);
            Response.Headers.CacheControl = "no-store";
            return Ok(acesso);
        }

        [HttpGet("minha")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> MinhaAssinatura()
        {
            if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
            var acesso = await _planos.ConsultarAsync(id);
            var registro = await _assinaturaRepository.ObterAssinaturaUsuario(id);
            var sincronizacaoPendente = registro != null &&
                !string.IsNullOrWhiteSpace(registro.StripeCustomerId) &&
                acesso.Plano is ("GRATIS" or "SEM_PLANO") &&
                registro.Status is not (StatusAssinatura.CANCELADA or StatusAssinatura.EXPIRADO);
            var servicos = await _planos.ContarServicosAsync(id);
            var profissionais = User.IsInRole("EMPRESA")
                ? await _planos.ContarProfissionaisAsync(id)
                : 0;
            Response.Headers.CacheControl = "no-store";
            return Ok(new
            {
                acesso.Plano,
                acesso.AcessoAtivo,
                acesso.RelatoriosLiberados,
                acesso.LimiteServicos,
                acesso.LimiteProfissionais,
                acesso.DataFim,
                acesso.Status,
                SincronizacaoPendente = sincronizacaoPendente,
                ServicosCadastrados = servicos,
                ProfissionaisVinculados = profissionais
            });
        }

        [HttpPost("sincronizar")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        [EnableRateLimiting("subscription-sync")]
        public async Task<IActionResult> SincronizarMinhaAssinatura()
        {
            if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
            try
            {
                var recuperada = await _stripePaymentService.RecuperarAssinaturaUsuarioAsync(id);
                if (recuperada)
                    _logger.LogInformation("Assinatura Stripe recuperada para UsuarioId={UsuarioId}", id);
                return await MinhaAssinatura();
            }
            catch (KeyNotFoundException)
            {
                return NotFound(new { Erro = "Usuario nao encontrado." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha ao recuperar assinatura Stripe. UsuarioId={UsuarioId}", id);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    Erro = "Nao foi possivel confirmar a assinatura agora. Nao realize outro pagamento.",
                    Codigo = "STRIPE_SINCRONIZACAO"
                });
            }
        }

        [HttpPost("checkout")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> CriarCheckout([FromBody] CriarCheckoutAssinaturaModel model)
        {
            if (!User.EhProprioUsuario(model.UsuarioId))
                return Forbid();

            try
            {
                var session = await _stripePaymentService.CriarCheckoutAssinatura(model);
                return Ok(session);
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(ex.Message);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Erro = ex.Message });
            }
            catch (CheckoutConflitoException ex)
            {
                _logger.LogInformation("Checkout bloqueado. UsuarioId={UsuarioId}; Plano={Plano}; Codigo={Codigo}", model.UsuarioId, model.Plano, ex.Codigo);
                return Conflict(new { Erro = ex.Message, Codigo = ex.Codigo });
            }
            catch (CheckoutConfiguracaoException ex)
            {
                _logger.LogWarning("Configuracao de checkout invalida. Plano={Plano}; Codigo={Codigo}; Detalhe={Detalhe}", model.Plano, ex.Codigo, ex.Message);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { Erro = ex.Message, Codigo = ex.Codigo });
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Estado inesperado ao criar checkout de assinatura");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new
                {
                    Erro = "Não foi possível iniciar a contratação. Consulte o suporte antes de tentar novamente.",
                    Codigo = "CHECKOUT_ESTADO_INVALIDO"
                });
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, "Stripe recusou a criacao do checkout");
                return StatusCode(StatusCodes.Status502BadGateway, new
                {
                    Erro = "Nao foi possivel criar a sessao de pagamento com a Stripe. Tente novamente ou fale com o suporte.",
                    Codigo = "STRIPE_INDISPONIVEL"
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro inesperado ao iniciar checkout de assinatura");
                return StatusCode(StatusCodes.Status500InternalServerError, new { Erro = "Erro interno ao iniciar o checkout." });
            }
        }

        [HttpGet("recursos")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> ListarRecursos()
        {
            if (!User.TryGetUsuarioId(out var id)) return Unauthorized();
            var itens = await _planos.ListarRecursosAsync(id,User.IsInRole("EMPRESA"));
            var resultado = new List<object>();
            foreach (var item in itens)
            {
                resultado.Add(new { item.Tipo, item.Id, item.Nome,
                    Ativo = await _planos.RecursoAtivoAsync(id, item.Tipo, item.Id) });
            }
            return Ok(resultado);
        }

        [HttpPut("recursos")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> AtualizarRecursosAtivos([FromBody] CriarCheckoutAssinaturaModel model)
        {
            if (!User.EhProprioUsuario(model.UsuarioId)) return Forbid();
            var atual = await _planos.ConsultarAsync(model.UsuarioId);
            if (!atual.AcessoAtivo || atual.Plano is not ("ESSENCIAL" or "INTERMEDIARIO" or "PREMIUM"))
                return Conflict(new { Erro = "Assinatura ativa obrigatoria para regularizar recursos." });
            try
            {
                await _planos.ValidarSelecaoAsync(model.UsuarioId, User.IsInRole("EMPRESA"), atual.Plano,
                    model.ServicosAtivos, model.ProfissionaisAtivos);
                await _planos.SalvarSelecaoAsync(model.UsuarioId, User.IsInRole("EMPRESA"), atual.Plano,
                    model.ServicosAtivos, model.ProfissionaisAtivos);
                return NoContent();
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Erro = ex.Message });
            }
        }

        [HttpPost("alterar-plano")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> AlterarPlano([FromBody] CriarCheckoutAssinaturaModel model)
        {
            if (!User.EhProprioUsuario(model.UsuarioId))
                return Forbid();

            try
            {
                var plano = PlanoAssinaturaCatalogo.Normalizar(model.Plano) ?? "";
                if (plano is not ("ESSENCIAL" or "INTERMEDIARIO" or "PREMIUM"))
                    return BadRequest(new { Erro = "Plano invalido." });
                await _planos.ValidarSelecaoAsync(model.UsuarioId, User.IsInRole("EMPRESA"), plano,
                    model.ServicosAtivos, model.ProfissionaisAtivos);
                await _stripePaymentService.AlterarPlanoAssinatura(model.UsuarioId, plano, model.ReativarRenovacao);
                await _planos.SalvarSelecaoAsync(model.UsuarioId, User.IsInRole("EMPRESA"), plano,
                    model.ServicosAtivos, model.ProfissionaisAtivos);
                return Ok(new { Mensagem = "Plano atualizado. O novo valor sera aplicado na proxima renovacao." });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { Erro = ex.Message });
            }
            catch (KeyNotFoundException)
            {
                return NotFound(new { Erro = "Assinatura nao encontrada." });
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Alteracao de plano nao permitida. UsuarioId={UsuarioId}", model.UsuarioId);
                return Conflict(new { Erro = ex.Message });
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, "Erro Stripe ao alterar plano. UsuarioId={UsuarioId}", model.UsuarioId);
                return StatusCode(502, new { Erro = "A Stripe nao conseguiu atualizar o plano." });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro interno ao alterar plano. UsuarioId={UsuarioId}", model.UsuarioId);
                return StatusCode(500, new { Erro = "Nao foi possivel atualizar o plano." });
            }
        }

        [HttpPost("portal")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> CriarPortal([FromBody] CriarPortalAssinaturaModel model)
        {
            if (!User.EhProprioUsuario(model.UsuarioId))
                return Forbid();

            try
            {
                var portal = await _stripePaymentService.CriarPortalAssinatura(model);
                return Ok(portal);
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(ex.Message);
            }
            catch (Exception)
            {
                return BadRequest(new { Erro = "Nao foi possivel abrir o portal da assinatura." });
            }
        }

        [HttpPost("{id}/cancelar")]
        [Authorize(Roles = "EMPRESA,AUTONOMO")]
        public async Task<IActionResult> CancelarAssinatura(int id, [FromBody] CancelarAssinaturaModel? model)
        {
            if (!User.EhProprioUsuario(id))
                return Forbid();

            try
            {
                var assinatura = await _stripePaymentService.CancelarAssinatura(id, model ?? new CancelarAssinaturaModel());
                return Ok(new
                {
                    assinatura.StripeSubscriptionId,
                    assinatura.StripeStatus,
                    assinatura.Status,
                    assinatura.CancelAtPeriodEnd,
                    assinatura.DataFimAssinatura
                });
            }
            catch (KeyNotFoundException ex)
            {
                return NotFound(ex.Message);
            }
            catch (Exception)
            {
                return BadRequest(new { Erro = "Nao foi possivel cancelar a assinatura." });
            }
        }

        [HttpPost("webhook")]
        [AllowAnonymous]
        public async Task<IActionResult> StripeWebhook()
        {
            // O corpo bruto e a assinatura sao repassados sem modificacoes.
            // Nunca registrar payload, Stripe-Signature nem segredos em logs.
            var signature = Request.Headers["Stripe-Signature"].ToString();
            var traceId = HttpContext.TraceIdentifier;
            if (string.IsNullOrWhiteSpace(signature))
            {
                _logger.LogWarning("Stripe webhook sem cabecalho Stripe-Signature. TraceId={TraceId}", traceId);
                return BadRequest(new { Erro = "Assinatura do webhook ausente.", Codigo = "STRIPE_SIGNATURE_MISSING" });
            }

            var json = await new StreamReader(HttpContext.Request.Body).ReadToEndAsync();
            try
            {
                await _stripePaymentService.ProcessarWebhook(json, signature);
                _logger.LogInformation("Stripe webhook processado. TraceId={TraceId}", traceId);
                return Ok();
            }
            catch (StripeException ex)
            {
                _logger.LogError(ex, "Falha de validacao ou processamento Stripe no webhook. Tipo={ExceptionType}, TraceId={TraceId}",
                    ex.GetType().Name, traceId);
                return BadRequest(new { Erro = "Evento Stripe rejeitado.", Codigo = "STRIPE_EVENT_INVALID", TraceId = traceId });
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogError(ex, "Configuracao ou formato de evento Stripe invalido. Tipo={ExceptionType}, TraceId={TraceId}",
                    ex.GetType().Name, traceId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { Erro = "Nao foi possivel processar o evento.", Codigo = "STRIPE_EVENT_PROCESSING", TraceId = traceId });
            }
            catch (PostgresException ex)
            {
                _logger.LogError(ex, "Falha PostgreSQL ao sincronizar assinatura Stripe. SqlState={SqlState}, Constraint={Constraint}, TraceId={TraceId}",
                    ex.SqlState, ex.ConstraintName, traceId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { Erro = "Falha ao sincronizar a assinatura.", Codigo = "SUBSCRIPTION_DATABASE_ERROR", TraceId = traceId });
            }
            catch (NpgsqlException ex)
            {
                _logger.LogError(ex, "Falha de conexao ou operacao PostgreSQL no webhook. TraceId={TraceId}", traceId);
                return StatusCode(StatusCodes.Status503ServiceUnavailable,
                    new { Erro = "Banco de dados temporariamente indisponivel.", Codigo = "SUBSCRIPTION_DATABASE_UNAVAILABLE", TraceId = traceId });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Falha inesperada ao processar webhook Stripe. Tipo={ExceptionType}, TraceId={TraceId}",
                    ex.GetType().Name, traceId);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new { Erro = "Falha interna ao processar o evento.", Codigo = "STRIPE_WEBHOOK_INTERNAL_ERROR", TraceId = traceId });
            }
        }
    }
}
