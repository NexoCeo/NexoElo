using SaaS.Domain.Models;

namespace SaaS.Application.Interfaces.Repositories;

public interface IRelatorioRepository
{
    Task<RelatorioMensalModel> ObterRelatorioMensalAsync(
        int usuarioId,
        int ano,
        int mes);
    Task<RelatorioMensalModel> ObterRelatorioPeriodoAsync(int usuarioId, DateTime inicio, DateTime fim);
    Task<List<string>> ObterDiasComMovimentoAsync(int usuarioId);
}
