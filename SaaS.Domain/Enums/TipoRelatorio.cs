namespace SaaS.Domain.Enums;

public enum TipoRelatorio
{
    RESUMO_FINANCEIRO,
    SERVICOS_MAIS_REALIZADOS,
    AGENDA_MENSAL,
    COMPARATIVO_FINANCEIRO,
    RECORRENCIA_CLIENTES,
    CLIENTES_SEM_RETORNO,
    PERDAS_FINANCEIRAS,
    PROJECAO_FATURAMENTO,
    RANKING_CLIENTES,
    FATURAMENTO_SERVICO,
    HORARIOS_DEMANDA,
    DESEMPENHO_GERAL,
    NEXO_INSIGHTS,
    SITUACAO_PAGAMENTOS
}

public static class TipoRelatorioExtensions
{
    public static bool TryFromRoute(string? value, out TipoRelatorio tipoRelatorio)
    {
        var normalized = value?
            .Trim()
            .Replace('-', '_')
            .ToUpperInvariant();

        return Enum.TryParse(normalized, out tipoRelatorio) &&
               Enum.IsDefined(tipoRelatorio);
    }

    public static string ToFileName(this TipoRelatorio tipoRelatorio)
    {
        return tipoRelatorio switch
        {
            TipoRelatorio.RESUMO_FINANCEIRO => "resumo-financeiro",
            TipoRelatorio.SERVICOS_MAIS_REALIZADOS => "servicos-mais-realizados",
            TipoRelatorio.AGENDA_MENSAL => "agenda-mensal",
            TipoRelatorio.COMPARATIVO_FINANCEIRO => "comparativo-financeiro",
            TipoRelatorio.RECORRENCIA_CLIENTES => "recorrencia-clientes",
            TipoRelatorio.CLIENTES_SEM_RETORNO => "clientes-sem-retorno",
            TipoRelatorio.PERDAS_FINANCEIRAS => "perdas-financeiras",
            TipoRelatorio.PROJECAO_FATURAMENTO => "projecao-faturamento",
            TipoRelatorio.RANKING_CLIENTES => "ranking-clientes",
            TipoRelatorio.FATURAMENTO_SERVICO => "faturamento-servico",
            TipoRelatorio.HORARIOS_DEMANDA => "horarios-demanda",
            TipoRelatorio.DESEMPENHO_GERAL => "desempenho-geral",
            TipoRelatorio.NEXO_INSIGHTS => "nexo-insights",
            TipoRelatorio.SITUACAO_PAGAMENTOS => "situacao-pagamentos",
            _ => throw new ArgumentOutOfRangeException(nameof(tipoRelatorio))
        };
    }
}
