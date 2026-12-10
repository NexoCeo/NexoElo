using SaaS.Domain.Models;

namespace SaaS.Application.Interfaces.Services
{
    public interface IStripePaymentService
    {
        Task<StripeCheckoutResponseModel> CriarCheckoutAssinatura(CriarCheckoutAssinaturaModel model);
        Task<StripePortalResponseModel> CriarPortalAssinatura(CriarPortalAssinaturaModel model);
        Task<StripeCancelamentoResponseModel> CancelarAssinatura(int usuarioId, CancelarAssinaturaModel model);
        Task<bool> RecuperarAssinaturaUsuarioAsync(int usuarioId);
        Task ProcessarWebhook(string json, string stripeSignature);
        Task AlterarPlanoAssinatura(int usuarioId, string plano, bool reativarRenovacao = false);
    }
}
