namespace SaaS.Api.Services;

// Fonte única da classificação usada nas métricas e na recuperação.
// A consulta original é preservada, inclusive limites e escopo de profissional.
public static class CustomerRecurrenceQuery
{
    public const string Sql = @"
                WITH atendimentos_base AS (
                    SELECT A.CLIENTE_FK, A.DATA_AGENDAMENTO,
                        LAG(A.DATA_AGENDAMENTO) OVER (
                            PARTITION BY A.CLIENTE_FK
                            ORDER BY A.DATA_AGENDAMENTO, A.ID_AGENDAMENTO
                        ) AS anterior
                    FROM AGENDAMENTOS A
                    JOIN SERVICOS S ON S.ID_SERVICO = A.SERVICO_FK
                    WHERE (S.USUARIO_FK = @UsuarioId OR A.PRESTADOR_FK = @UsuarioId)
                      AND A.STATUS_AGENDAMENTO = 'CONCLUIDO'
                      AND A.CLIENTE_FK IS NOT NULL
                      AND A.DATA_AGENDAMENTO < @Fim
                      AND (@ProfissionalId IS NULL OR A.PRESTADOR_FK = @ProfissionalId OR EXISTS (
                          SELECT 1 FROM AGENDAMENTO_SERVICOS APS
                          WHERE APS.AGENDAMENTO_FK = A.ID_AGENDAMENTO AND APS.PROFISSIONAL_FK = @ProfissionalId
                      ))
                ),
                recorrencia_agrupada AS (
                    SELECT CLIENTE_FK,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO < @Inicio) AS anteriores,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO >= @Inicio) AS atuais,
                        MAX(DATA_AGENDAMENTO) AS ultimo,
                        COALESCE(SUM(EXTRACT(EPOCH FROM (DATA_AGENDAMENTO - anterior)) / 86400.0)
                            FILTER (WHERE DATA_AGENDAMENTO >= @Inicio AND anterior IS NOT NULL), 0) AS dias_retorno,
                        COUNT(*) FILTER (WHERE DATA_AGENDAMENTO >= @Inicio AND anterior IS NOT NULL) AS retornos
                    FROM atendimentos_base
                    GROUP BY CLIENTE_FK
                )
                SELECT c.CLIENTE_FK, COALESCE(u.NOME_USUARIO, 'Cliente #' || c.CLIENTE_FK),
                       c.atuais, c.anteriores, c.ultimo,
                       CASE WHEN c.atuais >= 2 OR (c.atuais >= 1 AND c.anteriores >= 1) THEN 'recurring'
                            WHEN c.atuais = 1 AND c.anteriores = 0 THEN 'fresh'
                            ELSE 'inactive' END,
                       c.dias_retorno, c.retornos
                FROM recorrencia_agrupada c
                LEFT JOIN CLIENTES cl ON cl.ID_CLIENTE = c.CLIENTE_FK
                LEFT JOIN USUARIOS u ON u.ID_USUARIO = cl.USUARIO_FK
                ORDER BY c.ultimo DESC, c.CLIENTE_FK";
}
