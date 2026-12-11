namespace SaaS.Domain.Rules;

// Identificadores públicos dos planos e reconhecimento de preços históricos.
public static class PlanoAssinaturaCatalogo
{
    private static readonly (string Atual, string? ChaveAntiga)[] Planos =
    [
        ("ESSENCIAL", "Stripe:Prices:BASICO"),
        ("INTERMEDIARIO", null),
        ("PREMIUM", "Stripe:Prices:AVANCADO")
    ];

    public static string? Normalizar(string? plano) => plano?.Trim().ToUpperInvariant() switch
    {
        "BASICO" => "ESSENCIAL",
        "AVANCADO" => "PREMIUM",
        "INTERMEDIÁRIO" => "INTERMEDIARIO",
        var atual => atual
    };

    public static long PrecoMensalCentavos(string plano) => plano switch
    {
        "ESSENCIAL" => 5990,
        "INTERMEDIARIO" => 14990,
        "PREMIUM" => 24990,
        _ => throw new ArgumentException("Plano invalido.", nameof(plano))
    };

    public static string? ResolverPreco(string? priceId, Func<string, string?> configuracao)
    {
        if (string.IsNullOrWhiteSpace(priceId)) return null;
        string? encontrado = null;
        foreach (var (atual, chaveAntiga) in Planos)
        {
            if (!string.Equals(configuracao($"Stripe:Prices:{atual}")?.Trim(), priceId, StringComparison.Ordinal)
                && !string.Equals(configuracao($"Stripe:LegacyPrices:{atual}")?.Trim(), priceId, StringComparison.Ordinal)
                && !(chaveAntiga != null && string.Equals(configuracao(chaveAntiga)?.Trim(), priceId, StringComparison.Ordinal)))
                continue;
            if (encontrado != null) return null;
            encontrado = atual;
        }
        return encontrado;
    }
}
