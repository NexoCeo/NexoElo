namespace SaaS.Domain.Enums;

public enum TipoRelatorio
{
    FINANCEIRO,
    SERVICOS,
    AGENDA_E_OCUPACAO,
    CLIENTES,
    DESEMPENHO_GERAL,
    NEXO_INSIGHTS
}

public static class TipoRelatorioExtensions
{
    public static bool TryFromRoute(string? value, out TipoRelatorio tipoRelatorio)
    {
        tipoRelatorio = value?.Trim().ToLowerInvariant() switch
        {
            "financeiro" => TipoRelatorio.FINANCEIRO,
            "servicos" => TipoRelatorio.SERVICOS,
            "agenda-e-ocupacao" => TipoRelatorio.AGENDA_E_OCUPACAO,
            "clientes" => TipoRelatorio.CLIENTES,
            "desempenho-geral" => TipoRelatorio.DESEMPENHO_GERAL,
            "nexo-insights" => TipoRelatorio.NEXO_INSIGHTS,
            _ => (TipoRelatorio)(-1)
        };
        return Enum.IsDefined(tipoRelatorio);
    }

    public static bool PermitidoNoPlano(this TipoRelatorio tipo, string plano) =>
        Enum.IsDefined(tipo) && (plano is "PREMIUM" or "GRATIS" ||
            (plano == "INTERMEDIARIO" && tipo is TipoRelatorio.FINANCEIRO or TipoRelatorio.SERVICOS));

    public static string ToFileName(this TipoRelatorio tipo) => tipo switch
    {
        TipoRelatorio.FINANCEIRO => "financeiro",
        TipoRelatorio.SERVICOS => "servicos",
        TipoRelatorio.AGENDA_E_OCUPACAO => "agenda-e-ocupacao",
        TipoRelatorio.CLIENTES => "clientes",
        TipoRelatorio.DESEMPENHO_GERAL => "desempenho-geral",
        TipoRelatorio.NEXO_INSIGHTS => "nexo-insights",
        _ => throw new ArgumentOutOfRangeException(nameof(tipo))
    };
}
