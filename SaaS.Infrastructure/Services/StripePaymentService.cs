using Microsoft.Extensions.Configuration;
using SaaS.Application.Interfaces.Services;
using SaaS.Domain.Models;
using SaaS.Domain.Enums;
using SaaS.Domain.Rules;
using SaaS.Application.Interfaces.Repositories;
using Stripe;
using SaaS.Domain.Exceptions;

namespace SaaS.Infrastructure.Services
{
    public class StripePaymentService : IStripePaymentService
    {
        private readonly IAssinaturaRepository _assinaturaRepository;
        private readonly IConfiguration _configuration;
        private StripeClient? _stripeClient;
        private StripeClient Client => _stripeClient ??= new StripeClient(
            ObterConfiguracao("Stripe:SecretKey", "Configure Stripe:SecretKey para usar pagamentos via Stripe."));

        public StripePaymentService(IAssinaturaRepository assinaturaRepository, IConfiguration configuration)
        {
            _assinaturaRepository = assinaturaRepository;
            _configuration = configuration;
        }

        public async Task<StripeCheckoutResponseModel> CriarCheckoutAssinatura(CriarCheckoutAssinaturaModel model)
        {
            if (model.UsuarioId <= 0)
                throw new ArgumentException("UsuarioId inválido.");

            var plano = PlanoAssinaturaCatalogo.Normalizar(model.Plano);
            if (plano is not ("ESSENCIAL" or "INTERMEDIARIO" or "PREMIUM"))
                throw new ArgumentException("Selecione um plano valido: ESSENCIAL, INTERMEDIARIO ou PREMIUM.");
            var priceId = ObterPrecoConfigurado(plano);
            var successUrl = PrepararUrlSucesso(ObterConfiguracao("Stripe:SuccessUrl", "SuccessUrl da Stripe não configurada."));
            var cancelUrl = ObterConfiguracao("Stripe:CancelUrl", "CancelUrl da Stripe não configurada.");

            var usuario = await _assinaturaRepository.ObterAssinaturaUsuario(model.UsuarioId);
            if (usuario == null)
                throw new KeyNotFoundException("Usuário não encontrado.");

            if (usuario.Status is StatusAssinatura.ATIVA or StatusAssinatura.CANCELAMENTO_PENDENTE)
                throw new CheckoutConflitoException("ASSINATURA_EXISTENTE", "Já existe uma assinatura nesta conta. Consulte a assinatura ou gerencie o plano atual.");

            // Check configuration before reserving a new checkout.
            _ = Client;
            if (!await _assinaturaRepository.ReservarCheckoutAsync(usuario.UsuarioId))
            {
                var sessionId = await _assinaturaRepository.ObterSessaoCheckoutAtivaAsync(usuario.UsuarioId);
                if (!string.IsNullOrWhiteSpace(sessionId) && !string.IsNullOrWhiteSpace(usuario.StripeCustomerId))
                {
                    var sessao = await new Stripe.Checkout.SessionService(Client).GetAsync(sessionId);
                    if (sessao.Mode == "subscription" && sessao.CustomerId == usuario.StripeCustomerId
                        && sessao.Metadata != null
                        && sessao.Metadata.TryGetValue("usuario_id", out var owner) && owner == usuario.UsuarioId.ToString()
                        && sessao.Metadata.TryGetValue("price_id", out var preco) && preco == priceId
                        && sessao.Status == "open" && sessao.ExpiresAt > DateTime.UtcNow
                        && !string.IsNullOrWhiteSpace(sessao.Url))
                        return new StripeCheckoutResponseModel { SessionId = sessao.Id, Url = sessao.Url, Status = StatusAssinatura.PENDENTE };
                }
                throw new CheckoutConflitoException("CHECKOUT_EM_ANDAMENTO", "Já existe uma contratação em andamento. Retome o mesmo plano ou aguarde a confirmação/expiração do checkout anterior. Não pague novamente se já concluiu o pagamento.");
            }

            try
            {
                await ValidarPrecoStripeAsync(plano, priceId);
                return await CriarCheckoutReservadoAsync(usuario, priceId, successUrl, cancelUrl);
            }
            catch
            {
                await _assinaturaRepository.LiberarCheckoutAsync(usuario.UsuarioId);
                throw;
            }
        }

        private async Task<StripeCheckoutResponseModel> CriarCheckoutReservadoAsync(
            UsuarioAssinaturaInfoModel usuario, string priceId, string successUrl, string cancelUrl)
        {
            if (!string.IsNullOrWhiteSpace(usuario.StripeCustomerId))
            {
                var assinaturas = await new SubscriptionService(Client).ListAsync(new SubscriptionListOptions
                {
                    Customer = usuario.StripeCustomerId,
                    Status = "all",
                    Limit = 100
                });
                if (assinaturas.HasMore || assinaturas.Data.Any(s => s.Status is "active" or "trialing" or "past_due" or "unpaid" or "incomplete" or "paused"))
                    throw new CheckoutConflitoException("ASSINATURA_EXISTENTE", "Já existe uma assinatura ou cobrança em andamento na Stripe. Verifique a assinatura antes de contratar novamente.");
                
                }
            var customerId = usuario.StripeCustomerId;
            if (string.IsNullOrWhiteSpace(customerId))
            {
                customerId = await CriarClienteStripe(usuario);
                await _assinaturaRepository.AtualizarClienteStripe(usuario.UsuarioId, customerId);
            }

            // Alinhar o e-mail de cobrança com a normalização usada no contexto do usuário.
            // Atualiza também clientes Stripe criados antes desta correção.
            var emailNormalizado = usuario.Email?.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(emailNormalizado))
            {
                var customerService = new CustomerService(Client);
                var customer = await customerService.GetAsync(customerId);
                if (!string.Equals(customer.Email, emailNormalizado, StringComparison.Ordinal))
                    await customerService.UpdateAsync(customerId, new CustomerUpdateOptions { Email = emailNormalizado });
            }

            var metadata = CriarMetadata(usuario.UsuarioId, priceId);
            var options = new Stripe.Checkout.SessionCreateOptions
            {
                Mode = "subscription",
                ExpiresAt = DateTime.UtcNow.AddMinutes(31),
                SuccessUrl = successUrl,
                CancelUrl = cancelUrl,
                Customer = customerId,
                ClientReferenceId = usuario.UsuarioId.ToString(),
                AllowPromotionCodes = true,
                Metadata = metadata,
                SubscriptionData = new Stripe.Checkout.SessionSubscriptionDataOptions
                {
                    Metadata = metadata
                },
                LineItems = new List<Stripe.Checkout.SessionLineItemOptions>
                {
                    new()
                    {
                        Price = priceId,
                        Quantity = 1
                    }
                }
            };

            var service = new Stripe.Checkout.SessionService(Client);
            var session = await service.CreateAsync(options);

            await _assinaturaRepository.RegistrarSessaoCheckoutAsync(usuario.UsuarioId, session.Id);
            // Checkout nao libera nem suspende o periodo gratuito.
            // O webhook verificado confirma a assinatura antes de alterar o acesso.

            return new StripeCheckoutResponseModel
            {
                SessionId = session.Id,
                Url = session.Url ?? string.Empty,
                Status = StatusAssinatura.PENDENTE
            };
        }

        public async Task AlterarPlanoAssinatura(int usuarioId, string plano, bool reativarRenovacao = false)
        {
            if (usuarioId <= 0)
                throw new ArgumentException("Usuario invalido.");

            var planoNormalizado = PlanoAssinaturaCatalogo.Normalizar(plano);
            if (planoNormalizado is not ("ESSENCIAL" or "INTERMEDIARIO" or "PREMIUM"))
                throw new ArgumentException("Plano invalido.");

            var precoDestino = ObterPrecoConfigurado(planoNormalizado);
            var usuario = await _assinaturaRepository.ObterAssinaturaUsuario(usuarioId)
                ?? throw new KeyNotFoundException("Usuario nao encontrado.");

            if (usuario.Status is not (StatusAssinatura.ATIVA or StatusAssinatura.CANCELAMENTO_PENDENTE) ||
                string.IsNullOrWhiteSpace(usuario.StripeSubscriptionId))
                throw new InvalidOperationException("Nao existe assinatura ativa para alterar.");

            var servico = new SubscriptionService(Client);
            var atual = await servico.GetAsync(usuario.StripeSubscriptionId);
            if (atual.Status != "active")
                throw new InvalidOperationException("A assinatura precisa estar ativa e sem cancelamento agendado.");

            if (atual.CancelAtPeriodEnd && !reativarRenovacao)
                throw new InvalidOperationException("Confirme a reativacao da renovacao antes da mudanca.");

            if (!string.Equals(atual.CustomerId, usuario.StripeCustomerId, StringComparison.Ordinal))
                throw new InvalidOperationException("A assinatura nao pertence ao cliente esperado.");

            var item = atual.Items?.Data?.SingleOrDefault();
            if (item == null)
                throw new InvalidOperationException("A assinatura nao possui exatamente um item.");

            if (item.Price?.Id == precoDestino)
                throw new InvalidOperationException("Este ja e o plano atual.");

            await ValidarPrecoStripeAsync(planoNormalizado, precoDestino);

            // Sem cobranca proporcional imediata. O novo valor passa a valer na
            // proxima renovacao, enquanto os recursos mudam apos confirmacao Stripe.
            var alterada = await servico.UpdateAsync(atual.Id, new SubscriptionUpdateOptions
            {
                ProrationBehavior = "none",
                CancelAtPeriodEnd = reativarRenovacao ? false : null,
                Items = new List<SubscriptionItemOptions>
                {
                    new() { Id = item.Id, Price = precoDestino, Quantity = 1 }
                }
            });

            await SincronizarAssinatura(alterada, usuarioId);
        }

        public async Task<StripePortalResponseModel> CriarPortalAssinatura(CriarPortalAssinaturaModel model)
        {
            if (model.UsuarioId <= 0)
                throw new ArgumentException("UsuarioId inválido.");

            var returnUrl = ObterConfiguracao("Stripe:PortalReturnUrl", "ReturnUrl do portal da Stripe não configurada.");
            var usuario = await _assinaturaRepository.ObterAssinaturaUsuario(model.UsuarioId);
            if (usuario == null)
                throw new KeyNotFoundException("Usuário não encontrado.");

            var customerId = usuario.StripeCustomerId;
            if (string.IsNullOrWhiteSpace(customerId))
            {
                customerId = await CriarClienteStripe(usuario);
                await _assinaturaRepository.AtualizarClienteStripe(usuario.UsuarioId, customerId);
            }

            var options = new Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = customerId,
                ReturnUrl = returnUrl
            };

            var service = new Stripe.BillingPortal.SessionService(Client);
            var session = await service.CreateAsync(options);

            return new StripePortalResponseModel
            {
                Url = session.Url ?? string.Empty
            };
        }

        public async Task<StripeCancelamentoResponseModel> CancelarAssinatura(int usuarioId, CancelarAssinaturaModel model)
        {
            if (usuarioId <= 0)
                throw new ArgumentException("Usuário inválido.");

            var usuario = await _assinaturaRepository.ObterAssinaturaUsuario(usuarioId);
            if (usuario == null)
                throw new KeyNotFoundException("Usuário não encontrado.");

            if (string.IsNullOrWhiteSpace(usuario.StripeSubscriptionId))
                throw new InvalidOperationException("Usuário não possui assinatura Stripe vinculada.");

            var service = new SubscriptionService(Client);
            Subscription subscription;

            if (model.CancelarAoFimDoPeriodo)
            {
                subscription = await service.UpdateAsync(usuario.StripeSubscriptionId, new SubscriptionUpdateOptions
                {
                    CancelAtPeriodEnd = true
                });
            }
            else
            {
                subscription = await service.CancelAsync(usuario.StripeSubscriptionId, new SubscriptionCancelOptions
                {
                    InvoiceNow = model.GerarFaturaFinal,
                    Prorate = model.AplicarProporcional
                });
            }

            await SincronizarAssinatura(subscription, usuarioId);
            return CriarCancelamentoResponse(subscription);
        }

        // Recuperação de uma compra já confirmada, sem criar checkout ou cobrar novamente.
        public async Task<bool> RecuperarAssinaturaUsuarioAsync(int usuarioId)
        {
            var usuario = await _assinaturaRepository.ObterAssinaturaUsuario(usuarioId)
                ?? throw new KeyNotFoundException("Usuario nao encontrado.");
            if (string.IsNullOrWhiteSpace(usuario.StripeCustomerId))
                return false;

            if ((usuario.Status is StatusAssinatura.ATIVA or StatusAssinatura.CANCELAMENTO_PENDENTE)
                && !string.IsNullOrWhiteSpace(usuario.StripeSubscriptionId)
                && PlanoAssinaturaCatalogo.ResolverPreco(usuario.StripePriceId, chave => _configuration[chave]) != null
                && (!usuario.DataFimAssinatura.HasValue || usuario.DataFimAssinatura.Value > DateTime.UtcNow))
                return false;

            var service = new SubscriptionService(Client);
            var assinaturas = await service.ListAsync(new SubscriptionListOptions
            {
                Customer = usuario.StripeCustomerId,
                Status = "active",
                Limit = 100
            });
            if (assinaturas.HasMore || assinaturas.Data.Count != 1)
                return false;

            var options = new SubscriptionGetOptions();
            options.AddExpand("latest_invoice");
            var assinatura = await service.GetAsync(assinaturas.Data[0].Id, options);
            if (!StripeAssinaturaRecuperacao.PodeRecuperar(assinatura, usuario, chave => _configuration[chave], DateTime.UtcNow))
                return false;

            return await _assinaturaRepository.AtualizarAssinaturaStripe(
                usuario.UsuarioId, MapearStatus(assinatura), assinatura.CustomerId, assinatura.Id,
                ObterPriceId(assinatura), ObterDataFim(assinatura));
        }

        public async Task ProcessarWebhook(string json, string stripeSignature)
        {
            var endpointSecret = _configuration["Stripe:WebhookSecret"];
            if (string.IsNullOrWhiteSpace(endpointSecret))
                throw new InvalidOperationException("Configure Stripe:WebhookSecret para validar webhooks da Stripe.");

            var stripeEvent = EventUtility.ConstructEvent(json, stripeSignature, endpointSecret);
            if (string.IsNullOrWhiteSpace(stripeEvent.Id))
                throw new InvalidOperationException("Evento sem identificador.");

            if (await _assinaturaRepository.WebhookJaProcessadoAsync(stripeEvent.Id))
                return;

            switch (stripeEvent.Type)
            {
                case "checkout.session.completed":
                    await ProcessarCheckoutConcluido(stripeEvent);
                    break;
                case "customer.subscription.created":
                case "customer.subscription.updated":
                case "customer.subscription.deleted":
                    await ProcessarAssinaturaAtualizada(stripeEvent);
                    break;
            }
            await _assinaturaRepository.MarcarWebhookProcessadoAsync(stripeEvent.Id);
        }

        private async Task<string> CriarClienteStripe(UsuarioAssinaturaInfoModel usuario)
        {
            var customerService = new CustomerService(Client);
            var customer = await customerService.CreateAsync(new CustomerCreateOptions
            {
                Name = usuario.Nome,
                Email = usuario.Email?.Trim().ToLowerInvariant(),
                Metadata = new Dictionary<string, string>
                {
                    ["usuario_id"] = usuario.UsuarioId.ToString()
                }
            });

            return customer.Id;
        }

        private async Task ProcessarCheckoutConcluido(Event stripeEvent)
        {
            if (stripeEvent.Data.Object is not Stripe.Checkout.Session session || session.Mode != "subscription")
                return;

            var usuarioId = ObterUsuarioId(session.Metadata, session.ClientReferenceId);
            if (!usuarioId.HasValue || string.IsNullOrWhiteSpace(session.SubscriptionId))
                return;

            var subscriptionService = new SubscriptionService(Client);
            var subscription = await subscriptionService.GetAsync(session.SubscriptionId);

            await SincronizarAssinatura(subscription, usuarioId.Value);
        }

        private async Task ProcessarAssinaturaAtualizada(Event stripeEvent)
        {
            if (stripeEvent.Data.Object is not Subscription subscription)
                return;

            if (stripeEvent.Type != "customer.subscription.deleted")
                subscription = await new SubscriptionService(Client).GetAsync(subscription.Id);

            var usuarioId = ObterUsuarioId(subscription.Metadata, null);
            if (usuarioId.HasValue)
            {
                await SincronizarAssinatura(subscription, usuarioId.Value);
                return;
            }

            await _assinaturaRepository.AtualizarAssinaturaPorStripeSubscriptionId(
                subscription.Id,
                MapearStatus(subscription),
                subscription.CustomerId,
                ObterPriceId(subscription),
                ObterDataFim(subscription));
        }

        private async Task SincronizarAssinatura(Subscription subscription, int usuarioId)
        {
            await _assinaturaRepository.AtualizarAssinaturaStripe(
                usuarioId,
                MapearStatus(subscription),
                subscription.CustomerId,
                subscription.Id,
                ObterPriceId(subscription),
                ObterDataFim(subscription));
        }

        private static StatusAssinatura MapearStatus(Subscription subscription)
        {
            if (subscription.Status == "active" && subscription.CancelAtPeriodEnd)
                return StatusAssinatura.CANCELAMENTO_PENDENTE;

            return subscription.Status switch
            {
                "active" or "trialing" => StatusAssinatura.ATIVA,
                "canceled" => StatusAssinatura.CANCELADA,
                "incomplete_expired" => StatusAssinatura.EXPIRADO,
                "past_due" or "unpaid" or "incomplete" or "paused" => StatusAssinatura.PENDENTE,
                _ => StatusAssinatura.PENDENTE
            };
        }

        private static DateTime? ObterDataFim(Subscription subscription)
        {
            return subscription.Items?.Data?.FirstOrDefault()?.CurrentPeriodEnd
                ?? subscription.EndedAt
                ?? subscription.CanceledAt;
        }

        private static string? ObterPriceId(Subscription subscription)
        {
            return subscription.Items?.Data?.FirstOrDefault()?.Price?.Id;
        }

        private static StripeCancelamentoResponseModel CriarCancelamentoResponse(Subscription subscription)
        {
            return new StripeCancelamentoResponseModel
            {
                StripeSubscriptionId = subscription.Id,
                StripeStatus = subscription.Status,
                Status = MapearStatus(subscription),
                CancelAtPeriodEnd = subscription.CancelAtPeriodEnd,
                DataFimAssinatura = ObterDataFim(subscription)
            };
        }

        private static int? ObterUsuarioId(IDictionary<string, string>? metadata, string? clientReferenceId)
        {
            if (metadata != null &&
                metadata.TryGetValue("usuario_id", out var usuarioIdMetadata) &&
                int.TryParse(usuarioIdMetadata, out var usuarioId))
            {
                return usuarioId;
            }

            return int.TryParse(clientReferenceId, out var referenceId) ? referenceId : null;
        }

        private static Dictionary<string, string> CriarMetadata(int usuarioId, string priceId)
        {
            return new Dictionary<string, string>
            {
                ["usuario_id"] = usuarioId.ToString(),
                ["price_id"] = priceId
            };
        }

        // Keep the return marker independent of the deployed environment URL.
        // The marker only requests reconciliation; it is never proof of payment.
        public static string PrepararUrlSucesso(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new CheckoutConfiguracaoException("STRIPE_URL_INVALIDA", "Configure Stripe__SuccessUrl com uma URL absoluta válida.");
            var builder = new UriBuilder(uri);
            var query = builder.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => !string.Equals(Uri.UnescapeDataString(p.Split('=', 2)[0]), "assinatura", StringComparison.OrdinalIgnoreCase));
            builder.Query = string.Join("&", query.Append("assinatura=sucesso"));
            return builder.Uri.AbsoluteUri;
        }

        private string ObterPrecoConfigurado(string plano)
        {
            var chave = $"Stripe:Prices:{plano}";
            var priceId = ObterConfiguracao(chave, "Preco Stripe do plano nao configurado.").Trim();
            if (!priceId.StartsWith("price_", StringComparison.Ordinal) || priceId.Length <= 6)
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_ID_INVALIDO", $"Configure {chave.Replace(":", "__")} com um ID de preço (price_...), não de produto.");
            if (PlanoAssinaturaCatalogo.ResolverPreco(priceId, k => _configuration[k]) != plano)
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_AMBIGUO", $"Configuração ambigua do preço do plano {plano}. Confira {chave.Replace(":", "__")} e os IDs legados.");
            return priceId;
        }

        private async Task ValidarPrecoStripeAsync(string plano, string priceId)
        {
            var preco = await new PriceService(Client).GetAsync(priceId);
            var chave = $"Stripe__Prices__{plano}";
            if (!preco.Active)
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_INATIVO", $"{chave}: o preço cadastrado na Stripe está inativo.");
            if (!string.Equals(preco.Currency, "brl", StringComparison.OrdinalIgnoreCase))
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_MOEDA", $"{chave}: o preço deve estar em BRL.");
            if (preco.Recurring?.Interval != "month" || preco.Recurring?.IntervalCount != 1)
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_RECORRENCIA", $"{chave}: o preço deve ser recorrente a cada mês.");
            var esperado = PlanoAssinaturaCatalogo.PrecoMensalCentavos(plano);
            if (preco.UnitAmount != esperado)
                throw new CheckoutConfiguracaoException("STRIPE_PRECO_VALOR", $"{chave}: o valor deve ser {esperado} centavos de real por mês.");
        }

        private string ObterConfiguracao(string chaveConfiguracao, string mensagemErro)
        {
            var valor = _configuration[chaveConfiguracao];

            if (string.IsNullOrWhiteSpace(valor))
                throw new CheckoutConfiguracaoException("STRIPE_VARIAVEL_AUSENTE", $"Variavel ausente: {chaveConfiguracao.Replace(":", "__")}. {mensagemErro}");

            return valor.Trim();
        }
    }
}


