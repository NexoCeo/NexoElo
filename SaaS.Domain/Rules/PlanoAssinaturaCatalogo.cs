namespace SaaS.Domain.Rules;

// Mapeia IDs confiáveis da Stripe. As chaves legadas são apenas para leitura.
public static class PlanoAssinaturaCatalogo
{
    private static readonly (string Atual, string Legado)[] Planos =
    [
        ("ESSENCIAL", "BASICO"),
        ("PROFISSIONAL", "INTERMEDIARIO"),
        ("PREMIUM", "AVANCADO")
    ];

    public static string? ResolverPreco(string? priceId, Func<string, string?> configuracao)
    {
        if (string.IsNullOrWhiteSpace(priceId)) return null;
        string? encontrado = null;
        foreach (var (atual, legado) in Planos)
        {
            if (!string.Equals(configuracao($"Stripe:Prices:{atual}"), priceId, StringComparison.Ordinal)
                && !string.Equals(configuracao($"Stripe:Prices:{legado}"), priceId, StringComparison.Ordinal))
                continue;
            // Uma configuração ambígua não deve conceder um plano incorreto.
            if (encontrado != null) return null;
            encontrado = atual;
        }
        return encontrado;
    }
}
