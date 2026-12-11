using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Domain.Enums;
using SaaS.Domain.Models;

namespace SaaS.Infrastructure.Persistence.Repositories;

public sealed class RelatorioRepository : IRelatorioRepository
{
    private readonly string _connectionString;

    public RelatorioRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("A conexao com o banco nao foi configurada.");
    }

    public Task<RelatorioMensalModel> ObterRelatorioMensalAsync(
        int usuarioId,
        int ano,
        int mes)
    {
        if (usuarioId <= 0)
            throw new ArgumentException("Usuario invalido.");

        if (ano is < 2000 or > 2100 || mes is < 1 or > 12)
            throw new ArgumentException("Periodo invalido.");

        var inicio = new DateTime(ano, mes, 1);
        return ObterRelatorioPeriodoAsync(usuarioId,inicio,inicio.AddMonths(1).AddDays(-1));
    }

    public async Task<RelatorioMensalModel> ObterRelatorioPeriodoAsync(int usuarioId, DateTime inicio, DateTime fim)
    {
        if(usuarioId<=0 || fim.Date<inicio.Date || (fim.Date-inicio.Date).TotalDays>731 || inicio.Year<2000 || fim.Year>2100) throw new ArgumentException("Periodo invalido.");
        inicio=DateTime.SpecifyKind(inicio.Date,DateTimeKind.Unspecified);
        fim=DateTime.SpecifyKind(fim.Date.AddDays(1),DateTimeKind.Unspecified);

        const string sql = @"
            SELECT NOME_USUARIO, TIPO_USUARIO
            FROM USUARIOS
            WHERE ID_USUARIO = @UsuarioId;

            SELECT
                COUNT(*) AS TOTAL_AGENDAMENTOS,
                COUNT(*) FILTER (WHERE UPPER(A.STATUS_AGENDAMENTO) = 'AGENDADO') AS TOTAL_AGENDADOS,
                COUNT(*) FILTER (WHERE UPPER(A.STATUS_AGENDAMENTO) = 'CONCLUIDO') AS TOTAL_CONCLUIDOS,
                COUNT(*) FILTER (WHERE UPPER(A.STATUS_AGENDAMENTO) = 'CANCELADO') AS TOTAL_CANCELADOS,
                COALESCE(SUM(COALESCE((SELECT SUM(MS.VALOR_SERVICO) FROM AGENDAMENTO_SERVICOS APS JOIN SERVICOS MS ON MS.ID_SERVICO=APS.SERVICO_FK WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO), S.VALOR_SERVICO)) FILTER (
                    WHERE UPPER(A.STATUS_AGENDAMENTO) = 'CONCLUIDO'), 0) AS FATURAMENTO_TOTAL
            FROM AGENDAMENTOS A
            INNER JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
            WHERE S.USUARIO_FK = @UsuarioId
              AND A.DATA_AGENDAMENTO >= @Inicio
              AND A.DATA_AGENDAMENTO < @Fim;

            SELECT MS.NOME_SERVICO, COUNT(*) AS QUANTIDADE_CONCLUIDA,
                COALESCE(SUM(MS.VALOR_SERVICO),0) AS FATURAMENTO
            FROM AGENDAMENTOS A
            JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
            JOIN LATERAL (
                SELECT APS.SERVICO_FK FROM AGENDAMENTO_SERVICOS APS WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO
                UNION ALL SELECT A.SERVICO_FK WHERE NOT EXISTS (SELECT 1 FROM AGENDAMENTO_SERVICOS APS WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO)
            ) IT ON TRUE
            JOIN SERVICOS MS ON MS.ID_SERVICO=IT.SERVICO_FK
            WHERE S.USUARIO_FK=@UsuarioId AND A.DATA_AGENDAMENTO>=@Inicio AND A.DATA_AGENDAMENTO<@Fim
              AND UPPER(A.STATUS_AGENDAMENTO)='CONCLUIDO'
            GROUP BY MS.ID_SERVICO,MS.NOME_SERVICO
            ORDER BY QUANTIDADE_CONCLUIDA DESC,FATURAMENTO DESC,MS.NOME_SERVICO;

            SELECT
                DATE_TRUNC('day', A.DATA_AGENDAMENTO) AS DATA,
                COUNT(*) AS QUANTIDADE_CONCLUIDA,
                COALESCE(SUM(COALESCE((SELECT SUM(MS.VALOR_SERVICO) FROM AGENDAMENTO_SERVICOS APS JOIN SERVICOS MS ON MS.ID_SERVICO=APS.SERVICO_FK WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO), S.VALOR_SERVICO)), 0) AS FATURAMENTO
            FROM AGENDAMENTOS A
            INNER JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
            WHERE S.USUARIO_FK = @UsuarioId
              AND A.DATA_AGENDAMENTO >= @Inicio
              AND A.DATA_AGENDAMENTO < @Fim
              AND UPPER(A.STATUS_AGENDAMENTO) = 'CONCLUIDO'
            GROUP BY DATE_TRUNC('day', A.DATA_AGENDAMENTO)
            ORDER BY DATA;

            SELECT
                A.DATA_AGENDAMENTO, A.CLIENTE_FK,
                COALESCE(PG.STATUS,'NAO_INFORMADO') AS PAGAMENTO_STATUS,
                PG.VALOR_CENTAVOS / 100.0 AS PAGAMENTO_VALOR,
                COALESCE(CU.NOME_USUARIO, 'Cliente nao identificado') AS CLIENTE_NOME,
                COALESCE(PU.NOME_USUARIO, 'Prestador nao identificado') AS PRESTADOR_NOME,
                COALESCE((SELECT STRING_AGG(MS.NOME_SERVICO,' + ' ORDER BY MS.ID_SERVICO) FROM AGENDAMENTO_SERVICOS APS JOIN SERVICOS MS ON MS.ID_SERVICO=APS.SERVICO_FK WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO),S.NOME_SERVICO) AS NOME_SERVICO,
                A.STATUS_AGENDAMENTO,
                COALESCE((SELECT SUM(MS.VALOR_SERVICO) FROM AGENDAMENTO_SERVICOS APS JOIN SERVICOS MS ON MS.ID_SERVICO=APS.SERVICO_FK WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO), S.VALOR_SERVICO) AS VALOR_SERVICO
            FROM AGENDAMENTOS A
            INNER JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
            LEFT JOIN PAGAMENTOS_AGENDAMENTO_ASAAS PG ON PG.AGENDAMENTO_FK=A.ID_AGENDAMENTO AND PG.RECEBEDOR_USUARIO_FK=@UsuarioId
            LEFT JOIN CLIENTES C ON C.ID_CLIENTE = A.CLIENTE_FK
            LEFT JOIN USUARIOS CU ON CU.ID_USUARIO = C.USUARIO_FK
            LEFT JOIN USUARIOS PU ON PU.ID_USUARIO = A.PRESTADOR_FK
            WHERE S.USUARIO_FK = @UsuarioId
              AND A.DATA_AGENDAMENTO >= @Inicio
              AND A.DATA_AGENDAMENTO < @Fim
            ORDER BY A.DATA_AGENDAMENTO;

            SELECT COALESCE(SUM(COALESCE((SELECT SUM(MS.VALOR_SERVICO) FROM AGENDAMENTO_SERVICOS APS JOIN SERVICOS MS ON MS.ID_SERVICO=APS.SERVICO_FK WHERE APS.AGENDAMENTO_FK=A.ID_AGENDAMENTO), S.VALOR_SERVICO)),0) FROM AGENDAMENTOS A JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
            WHERE S.USUARIO_FK=@UsuarioId AND UPPER(A.STATUS_AGENDAMENTO)='CONCLUIDO' AND A.DATA_AGENDAMENTO>=@Anterior AND A.DATA_AGENDAMENTO<@Inicio;

            SELECT A.CLIENTE_FK, COALESCE(CU.NOME_USUARIO,'Cliente nao identificado') AS NOME,
                MIN(A.DATA_AGENDAMENTO) AS PRIMEIRO, MAX(A.DATA_AGENDAMENTO) AS ULTIMO,
                COUNT(*) FILTER (WHERE A.DATA_AGENDAMENTO>=@Inicio) AS NO_PERIODO
            FROM AGENDAMENTOS A JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
            LEFT JOIN CLIENTES C ON C.ID_CLIENTE=A.CLIENTE_FK
            LEFT JOIN USUARIOS CU ON CU.ID_USUARIO=C.USUARIO_FK
            WHERE S.USUARIO_FK=@UsuarioId AND A.CLIENTE_FK IS NOT NULL
              AND UPPER(A.STATUS_AGENDAMENTO)='CONCLUIDO' AND A.DATA_AGENDAMENTO<@Fim
            GROUP BY A.CLIENTE_FK,CU.NOME_USUARIO;";

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("@UsuarioId", usuarioId);
        command.Parameters.Add("@Inicio", NpgsqlDbType.Timestamp).Value = inicio;
        command.Parameters.Add("@Fim", NpgsqlDbType.Timestamp).Value = fim;
        command.Parameters.Add("@Anterior", NpgsqlDbType.Timestamp).Value = inicio.AddDays(-(fim-inicio).TotalDays);

        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
            throw new ArgumentException("Usuario nao encontrado.");

        var tipoUsuario = TipoUsuarioExtensions.FromDatabaseValue(
            reader.GetString(reader.GetOrdinal("TIPO_USUARIO")));

        if (tipoUsuario is not (TipoUsuario.EMPRESA or TipoUsuario.AUTONOMO))
            throw new UnauthorizedAccessException(
                "Apenas empresas e autonomos podem acessar relatorios.");

        var relatorio = new RelatorioMensalModel
        {
            ResponsavelNome = reader.GetString(reader.GetOrdinal("NOME_USUARIO")),
            ResponsavelTipo = tipoUsuario.ToDatabaseValue(),
            PeriodoInicio = inicio,
            PeriodoFim = fim.AddDays(-1)
        };

        await reader.NextResultAsync();
        if (await reader.ReadAsync())
        {
            relatorio.TotalAgendamentos = Convert.ToInt32(
                reader.GetInt64(reader.GetOrdinal("TOTAL_AGENDAMENTOS")));
            relatorio.TotalAgendados = Convert.ToInt32(
                reader.GetInt64(reader.GetOrdinal("TOTAL_AGENDADOS")));
            relatorio.TotalConcluidos = Convert.ToInt32(
                reader.GetInt64(reader.GetOrdinal("TOTAL_CONCLUIDOS")));
            relatorio.TotalCancelados = Convert.ToInt32(
                reader.GetInt64(reader.GetOrdinal("TOTAL_CANCELADOS")));
            relatorio.FaturamentoTotal = reader.GetDecimal(
                reader.GetOrdinal("FATURAMENTO_TOTAL"));
            relatorio.TicketMedio = relatorio.TotalConcluidos > 0
                ? relatorio.FaturamentoTotal / relatorio.TotalConcluidos
                : 0;
        }

        await reader.NextResultAsync();
        while (await reader.ReadAsync())
        {
            relatorio.Servicos.Add(new RelatorioServicoModel
            {
                Nome = reader.GetString(reader.GetOrdinal("NOME_SERVICO")),
                QuantidadeConcluida = Convert.ToInt32(
                    reader.GetInt64(reader.GetOrdinal("QUANTIDADE_CONCLUIDA"))),
                Faturamento = reader.GetDecimal(reader.GetOrdinal("FATURAMENTO"))
            });
        }

        await reader.NextResultAsync();
        while (await reader.ReadAsync())
        {
            relatorio.FaturamentoPorDia.Add(new RelatorioFaturamentoDiaModel
            {
                Data = reader.GetDateTime(reader.GetOrdinal("DATA")),
                QuantidadeConcluida = Convert.ToInt32(
                    reader.GetInt64(reader.GetOrdinal("QUANTIDADE_CONCLUIDA"))),
                Faturamento = reader.GetDecimal(reader.GetOrdinal("FATURAMENTO"))
            });
        }

        await reader.NextResultAsync();
        while (await reader.ReadAsync())
        {
            relatorio.Agendamentos.Add(new RelatorioAgendamentoItemModel
            {
                DataAgendamento = reader.GetDateTime(
                    reader.GetOrdinal("DATA_AGENDAMENTO")),
                ClienteId = reader.IsDBNull(reader.GetOrdinal("CLIENTE_FK")) ? null : reader.GetInt32(reader.GetOrdinal("CLIENTE_FK")),
                PagamentoStatus = reader.GetString(reader.GetOrdinal("PAGAMENTO_STATUS")),
                PagamentoValor = reader.IsDBNull(reader.GetOrdinal("PAGAMENTO_VALOR")) ? null : reader.GetDecimal(reader.GetOrdinal("PAGAMENTO_VALOR")),
                ClienteNome = reader.GetString(reader.GetOrdinal("CLIENTE_NOME")),
                PrestadorNome = reader.GetString(reader.GetOrdinal("PRESTADOR_NOME")),
                ServicoNome = reader.GetString(reader.GetOrdinal("NOME_SERVICO")),
                Status = reader.GetString(reader.GetOrdinal("STATUS_AGENDAMENTO")),
                Valor = reader.GetDecimal(reader.GetOrdinal("VALOR_SERVICO"))
            });
        }

        await reader.NextResultAsync();
        if (await reader.ReadAsync()) relatorio.FaturamentoAnterior = reader.GetDecimal(0);
        await reader.NextResultAsync();
        while (await reader.ReadAsync())
            relatorio.ClientesHistorico.Add(new RelatorioClienteHistoricoModel {
                ClienteId=reader.GetInt32(0), Nome=reader.GetString(1), Primeiro=reader.GetDateTime(2),
                Ultimo=reader.GetDateTime(3), ConcluidosPeriodo=Convert.ToInt32(reader.GetInt64(4))
            });
        return relatorio;
    }
    public async Task<List<string>> ObterDiasComMovimentoAsync(int usuarioId)
    {
        const string sql = @"SELECT DISTINCT A.DATA_AGENDAMENTO::date AS DIA
            FROM AGENDAMENTOS A JOIN SERVICOS S ON S.ID_SERVICO=A.SERVICO_FK
            WHERE S.USUARIO_FK=@UsuarioId AND A.DATA_AGENDAMENTO IS NOT NULL
            ORDER BY DIA DESC";
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql,connection);
        command.Parameters.AddWithValue("UsuarioId",usuarioId);
        await using var reader = await command.ExecuteReaderAsync();
        var dias = new List<string>();
        while(await reader.ReadAsync())
            dias.Add(reader.GetFieldValue<DateOnly>(0).ToString("yyyy-MM-dd",System.Globalization.CultureInfo.InvariantCulture));
        return dias;
    }
}
