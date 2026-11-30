using SaaS.Domain.Enums;
using SaaS.Domain.Models;

namespace SaaS.Application.Interfaces.Services;

public interface IRelatorioService
{
    Task<RelatorioArquivoModel> GerarRelatorioAsync(
        int usuarioId,
        TipoRelatorio tipo,
        int ano,
        int mes);
    Task<RelatorioArquivoModel> GerarRelatorioPeriodoAsync(int usuarioId, TipoRelatorio tipo, DateTime inicio, DateTime fim);
    Task<List<string>> ObterDiasComMovimentoAsync(int usuarioId);
}
