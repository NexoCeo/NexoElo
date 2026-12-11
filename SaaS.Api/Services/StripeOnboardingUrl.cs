namespace SaaS.Api.Services;

public static class StripeOnboardingUrl
{
    public static bool TentarValidar(string? link, out Uri? destino, out string motivo)
    {
        destino = null;
        if (string.IsNullOrWhiteSpace(link)) { motivo = "STRIPE_LINK_AUSENTE"; return false; }
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        { motivo = "STRIPE_LINK_FORMATO_INVALIDO"; return false; }
        // Hosts oficiais usados por Accounts v2 e Connect Onboarding.
        if (!uri.IdnHost.Equals("accounts.stripe.com", StringComparison.OrdinalIgnoreCase) &&
            !uri.IdnHost.Equals("connect.stripe.com", StringComparison.OrdinalIgnoreCase))
        { motivo = "STRIPE_LINK_DOMINIO_INESPERADO"; return false; }
        destino = uri;
        motivo = "OK";
        return true;
    }
}
