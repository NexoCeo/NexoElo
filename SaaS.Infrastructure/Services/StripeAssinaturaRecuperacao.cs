using SaaS.Domain.Enums;
using SaaS.Domain.Models;
using SaaS.Domain.Rules;
using Stripe;

namespace SaaS.Infrastructure.Services;

public static class StripeAssinaturaRecuperacao
{
    // Nunca concede acesso com base no redirecionamento do navegador ou apenas no e-mail.
    public static bool PodeRecuperar(Subscription assinatura, UsuarioAssinaturaInfoModel usuario,
        Func<string, string?> configuracao, DateTime agoraUtc)
    {
        if (usuario.UsuarioId <= 0 || string.IsNullOrWhiteSpace(usuario.StripeCustomerId)
            || string.IsNullOrWhiteSpace(assinatura.Id)
            || !string.Equals(assinatura.CustomerId, usuario.StripeCustomerId, StringComparison.Ordinal)
            || assinatura.Status != "active" || assinatura.CollectionMethod != "charge_automatically"
            || assinatura.LatestInvoice?.Status != "paid")
            return false;

        if (assinatura.Metadata == null
            || !assinatura.Metadata.TryGetValue("usuario_id", out var id)
            || !int.TryParse(id, out var usuarioId) || usuarioId != usuario.UsuarioId)
            return false;

        // Não substitui outra assinatura ainda em vigor.
        if (!string.IsNullOrWhiteSpace(usuario.StripeSubscriptionId)
            && usuario.StripeSubscriptionId != assinatura.Id
            && usuario.Status is not (StatusAssinatura.CANCELADA or StatusAssinatura.EXPIRADO or StatusAssinatura.NAO_ATIVA))
            return false;

        var itens = assinatura.Items?.Data;
        if (itens == null || itens.Count != 1) return false;
        var item = itens[0];
        return item.CurrentPeriodEnd > agoraUtc
            && PlanoAssinaturaCatalogo.ResolverPreco(item.Price?.Id, configuracao) != null;
    }
}
