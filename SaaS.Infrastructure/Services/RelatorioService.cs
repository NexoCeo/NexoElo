using System.Globalization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using SaaS.Application.Interfaces.Repositories;
using SaaS.Application.Interfaces.Services;
using SaaS.Domain.Enums;
using SaaS.Domain.Models;

namespace SaaS.Infrastructure.Services;

public sealed class RelatorioService : IRelatorioService
{
    private static readonly CultureInfo CulturaBrasil = CultureInfo.GetCultureInfo("pt-BR");
    private const string CorPrimaria = "#315FCC";
    private const string CorTexto = "#202735";
    private const string CorTextoSecundario = "#667085";
    private const string CorBorda = "#D8DEE9";
    private const string CorFundoSuave = "#F4F7FC";

    private static readonly IReadOnlyDictionary<string, string> EnglishLabels =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Faturamento"] = "Revenue",
            ["Concluídos"] = "Completed",
            ["Ticket médio"] = "Average ticket",
            ["Cancelados"] = "Canceled",
            ["Faturamento por dia"] = "Daily revenue",
            ["Nenhum atendimento concluído gerou faturamento neste período."] = "No completed appointments generated revenue during this period.",
            ["Data"] = "Date",
            ["Atendimentos"] = "Appointments",
            ["Mais realizado"] = "Most booked",
            ["Sem dados"] = "No data",
            ["Execuções"] = "Completed appointments",
            ["Serviços ativos"] = "Active services",
            ["Ranking de serviços concluídos"] = "Ranking of completed services",
            ["Nenhum serviço foi concluído neste período."] = "No services were completed during this period.",
            ["Serviço"] = "Service",
            ["Participação"] = "Share",
            ["Total"] = "Total",
            ["Agendados"] = "Scheduled",
            ["Agendamentos do período"] = "Appointments during this period",
            ["Nenhum agendamento foi encontrado neste período."] = "No appointments were found during this period.",
            ["Data e hora"] = "Date and time",
            ["Cliente"] = "Customer",
            ["Prestador"] = "Professional",
            ["Status"] = "Status",
            ["Valor"] = "Price",
            ["Resumo financeiro mensal"] = "Monthly financial summary",
            ["Serviços mais realizados"] = "Most performed services",
            ["Agenda mensal"] = "Monthly calendar",
            ["Valores calculados somente a partir de atendimentos concluídos."] = "Values calculated only from completed appointments.",
            ["Ranking por quantidade de atendimentos concluídos no período."] = "Ranking by the number of completed appointments during this period.",
            ["Visão consolidada de todos os agendamentos e seus status."] = "Overview of all appointments and their statuses.",
            ["Agendado"] = "Scheduled",
            ["Concluído"] = "Completed",
            ["Cancelado"] = "Canceled",
        };

    private static bool IsEnglish => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
    private static string L(string label) =>
        IsEnglish && EnglishLabels.TryGetValue(label, out var translation) ? translation : label;
    private static CultureInfo NumeroCulture => IsEnglish ? CultureInfo.GetCultureInfo("en-US") : CulturaBrasil;

    private readonly IRelatorioRepository _relatorioRepository;

    static RelatorioService()
    {
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public RelatorioService(IRelatorioRepository relatorioRepository)
    {
        _relatorioRepository = relatorioRepository;
    }

    public async Task<RelatorioArquivoModel> GerarRelatorioAsync(
        int usuarioId,
        TipoRelatorio tipo,
        int ano,
        int mes)
    {
        var dados = await _relatorioRepository.ObterRelatorioMensalAsync(
            usuarioId,
            ano,
            mes);

        return GerarArquivo(dados,tipo,$"{ano:D4}-{mes:D2}");
    }

    public async Task<RelatorioArquivoModel> GerarRelatorioPeriodoAsync(int usuarioId, TipoRelatorio tipo, DateTime inicio, DateTime fim)
    {
        var dados=await _relatorioRepository.ObterRelatorioPeriodoAsync(usuarioId,inicio,fim);
        return GerarArquivo(dados,tipo,$"{inicio:yyyy-MM-dd}_{fim:yyyy-MM-dd}");
    }

    public Task<List<string>> ObterDiasComMovimentoAsync(int usuarioId) => _relatorioRepository.ObterDiasComMovimentoAsync(usuarioId);

    private static RelatorioArquivoModel GerarArquivo(RelatorioMensalModel dados, TipoRelatorio tipo, string referencia)
    {
        var conteudo = Document.Create(document =>
        {
            document.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(style => style
                    .FontFamily(Fonts.Lato)
                    .FontSize(9)
                    .FontColor(CorTexto));

                page.Header().Element(container => ComporCabecalho(container, dados, tipo));
                page.Content().PaddingVertical(18).Element(container =>
                    ComporConteudo(container, dados, tipo));
                page.Footer().Element(ComporRodape);
            });
        }).GeneratePdf();

        return new RelatorioArquivoModel
        {
            NomeArquivo = $"{tipo.ToFileName()}-{referencia}.pdf",
            Conteudo = conteudo
        };
    }

    private static void ComporCabecalho(
        IContainer container,
        RelatorioMensalModel dados,
        TipoRelatorio tipo)
    {
        container.Column(column =>
        {
            column.Spacing(5);
            column.Item().Text(tipo == TipoRelatorio.AGENDA_MENSAL && (dados.PeriodoInicio.Day != 1 || dados.PeriodoFim != dados.PeriodoInicio.AddMonths(1).AddDays(-1)) ? Texto("Agenda do período","Calendar by period") : tipo == TipoRelatorio.RESUMO_FINANCEIRO && (dados.PeriodoInicio.Day != 1 || dados.PeriodoFim != dados.PeriodoInicio.AddMonths(1).AddDays(-1)) ? Texto("Resumo financeiro","Financial summary") : ObterTitulo(tipo))
                .FontSize(22)
                .SemiBold()
                .FontColor(CorPrimaria);
            column.Item().Text(dados.ResponsavelNome)
                .FontSize(12)
                .SemiBold();
            column.Item().Text(
                    $"{(IsEnglish ? "Period" : "Período")}: {dados.PeriodoInicio.ToString(IsEnglish ? "MM/dd/yyyy" : "dd/MM/yyyy")} {(IsEnglish ? "to" : "a")} {dados.PeriodoFim.ToString(IsEnglish ? "MM/dd/yyyy" : "dd/MM/yyyy")}")
                .FontColor(CorTextoSecundario);
            column.Item().PaddingTop(7).LineHorizontal(1).LineColor(CorBorda);
        });
    }

    private static void ComporConteudo(
        IContainer container,
        RelatorioMensalModel dados,
        TipoRelatorio tipo)
    {
        container.Column(column =>
        {
            column.Spacing(16);
            column.Item().Text(L(ObterDescricao(tipo))).FontColor(CorTextoSecundario);

            switch (tipo)
            {
                case TipoRelatorio.RESUMO_FINANCEIRO:
                    ComporResumoFinanceiro(column, dados);
                    break;
                case TipoRelatorio.SERVICOS_MAIS_REALIZADOS:
                    ComporServicosMaisRealizados(column, dados);
                    break;
                case TipoRelatorio.AGENDA_MENSAL:
                    ComporAgendaMensal(column, dados);
                    break;
                default:
                    ComporAnalitico(column, dados, tipo);
                    break;
            }
        });
    }

    private static void ComporResumoFinanceiro(ColumnDescriptor column, RelatorioMensalModel dados)
    {
        column.Item().Element(container => ComporIndicadores(container,
        [
            (L("Faturamento"), FormatarMoeda(dados.FaturamentoTotal)),
            (L("Concluídos"), dados.TotalConcluidos.ToString(NumeroCulture)),
            (L("Ticket médio"), FormatarMoeda(dados.TicketMedio)),
            (L("Cancelados"), dados.TotalCancelados.ToString(NumeroCulture))
        ]));

        column.Item().Text(L("Faturamento por dia")).FontSize(13).SemiBold();

        if (dados.FaturamentoPorDia.Count == 0)
        {
            column.Item().Element(container => ComporEstadoVazio(
                container,
                "Nenhum atendimento concluído gerou faturamento neste período."));
            return;
        }

        column.Item().Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
            });

            ComporCabecalhoTabela(table, L("Data"), L("Atendimentos"), L("Faturamento"));

            foreach (var item in dados.FaturamentoPorDia)
            {
                table.Cell().Element(CelulaTabela).Text(item.Data.ToString(IsEnglish ? "MM/dd/yyyy" : "dd/MM/yyyy"));
                table.Cell().Element(CelulaTabela).Text(
                    item.QuantidadeConcluida.ToString(NumeroCulture));
                table.Cell().Element(CelulaTabela).Text(FormatarMoeda(item.Faturamento));
            }
        });
    }

    private static void ComporServicosMaisRealizados(
        ColumnDescriptor column,
        RelatorioMensalModel dados)
    {
        var maisRealizado = dados.Servicos.FirstOrDefault();

        column.Item().Element(container => ComporIndicadores(container,
        [
            (L("Mais realizado"), maisRealizado?.Nome ?? L("Sem dados")),
            (L("Execuções"), dados.TotalConcluidos.ToString(NumeroCulture)),
            (L("Serviços ativos"), dados.Servicos.Count.ToString(NumeroCulture)),
            (L("Faturamento"), FormatarMoeda(dados.FaturamentoTotal))
        ]));

        column.Item().Text(L("Ranking de serviços concluídos")).FontSize(13).SemiBold();

        if (dados.Servicos.Count == 0)
        {
            column.Item().Element(container => ComporEstadoVazio(
                container,
                "Nenhum serviço foi concluído neste período."));
            return;
        }

        column.Item().Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.ConstantColumn(28);
                columns.RelativeColumn(4);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
            });

            ComporCabecalhoTabela(
                table,
                "#",
                "Serviço",
                "Execuções",
                "Participação",
                "Faturamento");

            for (var index = 0; index < dados.Servicos.Count; index++)
            {
                var servico = dados.Servicos[index];
                var totalServicos = dados.Servicos.Sum(s=>s.QuantidadeConcluida);
                var participacao = totalServicos > 0
                    ? (decimal)servico.QuantidadeConcluida / totalServicos
                    : 0;

                table.Cell().Element(CelulaTabela).Text((index + 1).ToString(NumeroCulture));
                table.Cell().Element(CelulaTabela).Text(servico.Nome);
                table.Cell().Element(CelulaTabela).Text(
                    servico.QuantidadeConcluida.ToString(NumeroCulture));
                table.Cell().Element(CelulaTabela).Text(
                    participacao.ToString("P1", NumeroCulture));
                table.Cell().Element(CelulaTabela).Text(FormatarMoeda(servico.Faturamento));
            }
        });
    }

    private static void ComporAgendaMensal(ColumnDescriptor column, RelatorioMensalModel dados)
    {
        column.Item().Element(container => ComporIndicadores(container,
        [
            (L("Total"), dados.TotalAgendamentos.ToString(NumeroCulture)),
            (L("Agendados"), dados.TotalAgendados.ToString(NumeroCulture)),
            (L("Concluídos"), dados.TotalConcluidos.ToString(NumeroCulture)),
            (L("Cancelados"), dados.TotalCancelados.ToString(NumeroCulture))
        ]));

        column.Item().Text(L("Agendamentos do período")).FontSize(13).SemiBold();

        if (dados.Agendamentos.Count == 0)
        {
            column.Item().Element(container => ComporEstadoVazio(
                container,
                "Nenhum agendamento foi encontrado neste período."));
            return;
        }

        column.Item().Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(1.4f);
                columns.RelativeColumn(1.5f);
            });

            ComporCabecalhoTabela(
                table,
                "Data e hora",
                "Cliente",
                "Prestador",
                "Serviço",
                "Status",
                "Valor");

            foreach (var item in dados.Agendamentos)
            {
                table.Cell().Element(CelulaTabela).Text(
                    item.DataAgendamento.ToString(IsEnglish ? "MM/dd HH:mm" : "dd/MM HH:mm"));
                table.Cell().Element(CelulaTabela).Text(item.ClienteNome);
                table.Cell().Element(CelulaTabela).Text(item.PrestadorNome);
                table.Cell().Element(CelulaTabela).Text(item.ServicoNome);
                table.Cell().Element(CelulaTabela).Text(FormatarStatus(item.Status));
                table.Cell().Element(CelulaTabela).Text(FormatarMoeda(item.Valor));
            }
        });
    }

    private static string N(int value) => value.ToString(NumeroCulture);
    private static string Data(DateTime value) => value.ToString(IsEnglish ? "MM/dd/yyyy" : "dd/MM/yyyy");
    private static string Texto(string pt, string en) => IsEnglish ? en : pt;
    private static void ComporTabelaAnalitica(ColumnDescriptor column, string[] headers, IEnumerable<string[]> rows)
    {
        var items = rows.ToList();
        if(items.Count == 0) {
            column.Item().Element(c => ComporEstadoVazio(c, Texto("Nenhum registro no período.", "No records in this period.")));
            return;
        }
        column.Item().Table(table => {
            table.ColumnsDefinition(c => { foreach(var _ in headers) c.RelativeColumn(); });
            ComporCabecalhoTabela(table, headers);
            foreach(var row in items)
                foreach(var cell in row) table.Cell().Element(CelulaTabela).Text(cell);
        });
    }

    private static void ComporAnalitico(ColumnDescriptor column, RelatorioMensalModel d, TipoRelatorio tipo)
    {
        var concluidos = d.Agendamentos.Where(a=>a.Status.Equals("CONCLUIDO",StringComparison.OrdinalIgnoreCase)).ToList();
        var cancelados = d.Agendamentos.Where(a=>a.Status.Equals("CANCELADO",StringComparison.OrdinalIgnoreCase)).ToList();
        var novos = d.ClientesHistorico.Where(c=>c.ConcluidosPeriodo==1 && c.Primeiro>=d.PeriodoInicio).ToList();
        var recorrentes = d.ClientesHistorico.Where(c=>c.ConcluidosPeriodo>0 && (c.ConcluidosPeriodo>1 || c.Primeiro<d.PeriodoInicio)).ToList();
        var semRetorno = d.ClientesHistorico.Where(c=>c.ConcluidosPeriodo==0).ToList();
        var futuros = d.Agendamentos.Where(a=>a.Status.Equals("AGENDADO",StringComparison.OrdinalIgnoreCase) && a.DataAgendamento>=DateTime.UtcNow.AddHours(-3)).ToList();
        void T(string[] headers, IEnumerable<string[]> rows) => ComporTabelaAnalitica(column,headers,rows);
        void Indicadores(params (string,string)[] items) => column.Item().Element(c=>ComporIndicadores(c,items));
        string C(string pt,string en)=>Texto(pt,en);
        switch(tipo) {
            case TipoRelatorio.COMPARATIVO_FINANCEIRO:
                Indicadores((C("Período anterior","Previous period"),FormatarMoeda(d.FaturamentoAnterior)),(L("Faturamento"),FormatarMoeda(d.FaturamentoTotal)),(C("Variação","Change"),d.FaturamentoAnterior==0?L("Sem dados"):((d.FaturamentoTotal-d.FaturamentoAnterior)/d.FaturamentoAnterior).ToString("P1",NumeroCulture)));
                ComporResumoFinanceiro(column,d);
                break;
            case TipoRelatorio.RECORRENCIA_CLIENTES:
            case TipoRelatorio.CLIENTES_SEM_RETORNO:
                Indicadores((C("Recorrentes","Returning"),N(recorrentes.Count)),(C("Novos","New"),N(novos.Count)),(C("Sem retorno","No return"),N(semRetorno.Count)));
                var clientes = tipo==TipoRelatorio.CLIENTES_SEM_RETORNO?semRetorno:recorrentes.Concat(novos).Concat(semRetorno).ToList();
                T([L("Cliente"),C("Perfil","Profile"),C("Último atendimento","Last visit"),L("Concluídos")],clientes.OrderBy(c=>c.Nome).Select(c=>new[]{c.Nome,c.ConcluidosPeriodo==0?C("Sem retorno","No return"):novos.Contains(c)?C("Novo","New"):C("Recorrente","Returning"),Data(c.Ultimo),N(c.ConcluidosPeriodo)}));
                break;
            case TipoRelatorio.PERDAS_FINANCEIRAS:
            case TipoRelatorio.PROJECAO_FATURAMENTO:
                var lista=tipo==TipoRelatorio.PERDAS_FINANCEIRAS?cancelados:futuros;
                Indicadores((L("Atendimentos"),N(lista.Count)),(L("Valor"),FormatarMoeda(lista.Sum(a=>a.Valor))));
                T([L("Data"),L("Cliente"),L("Serviço"),L("Valor")],lista.Select(a=>new[]{Data(a.DataAgendamento),a.ClienteNome,a.ServicoNome,FormatarMoeda(a.Valor)}));
                break;
            case TipoRelatorio.RANKING_CLIENTES:
                T([L("Cliente"),L("Concluídos"),L("Faturamento")],concluidos.Where(a=>a.ClienteId.HasValue).GroupBy(a=>a.ClienteId).OrderByDescending(g=>g.Count()).Select(g=>new[]{g.First().ClienteNome,N(g.Count()),FormatarMoeda(g.Sum(a=>a.Valor))}));
                break;
            case TipoRelatorio.FATURAMENTO_SERVICO:
                T([L("Serviço"),L("Execuções"),L("Faturamento")],d.Servicos.OrderByDescending(a=>a.Faturamento).Select(a=>new[]{a.Nome,N(a.QuantidadeConcluida),FormatarMoeda(a.Faturamento)}));
                break;
            case TipoRelatorio.HORARIOS_DEMANDA:
                T([C("Dia da semana","Weekday"),C("Hora","Hour"),L("Atendimentos")],d.Agendamentos.GroupBy(a=>(a.DataAgendamento.DayOfWeek,a.DataAgendamento.Hour)).OrderByDescending(g=>g.Count()).Select(g=>new[]{NumeroCulture.DateTimeFormat.GetDayName(g.Key.DayOfWeek),g.Key.Hour.ToString("D2")+":00",N(g.Count())}));
                break;
            case TipoRelatorio.SITUACAO_PAGAMENTOS:
                T([L("Status"),L("Atendimentos"),C("Valor registrado","Recorded amount")],d.Agendamentos.GroupBy(a=>a.PagamentoStatus).Select(g=>new[]{g.Key,N(g.Count()),g.Any(a=>a.PagamentoValor.HasValue)?FormatarMoeda(g.Sum(a=>a.PagamentoValor??0)):L("Sem dados")}));
                break;
            case TipoRelatorio.DESEMPENHO_GERAL:
            case TipoRelatorio.NEXO_INSIGHTS:
                Indicadores((L("Total"),N(d.TotalAgendamentos)),(L("Concluídos"),N(d.TotalConcluidos)),(L("Faturamento"),FormatarMoeda(d.FaturamentoTotal)),(L("Ticket médio"),FormatarMoeda(d.TicketMedio)));
                T([C("Indicador","Indicator"),L("Valor")],new[]{new[]{C("Taxa de cancelamento","Cancellation rate"),d.TotalAgendamentos==0?L("Sem dados"):((decimal)d.TotalCancelados/d.TotalAgendamentos).ToString("P1",NumeroCulture)},new[]{C("Valor cancelado (não é perda líquida)","Canceled value (not net loss)"),FormatarMoeda(cancelados.Sum(a=>a.Valor))},new[]{C("Clientes novos","New customers"),N(novos.Count)},new[]{C("Clientes recorrentes","Returning customers"),N(recorrentes.Count)},new[]{C("Clientes sem retorno","Customers without return"),N(semRetorno.Count)}});
                if(tipo==TipoRelatorio.NEXO_INSIGHTS) {
                    if(cancelados.Count>0) column.Item().Text(C("Revise os cancelamentos e verifique se os horários foram preenchidos novamente.","Review cancellations and whether slots were filled again."));
                    if(semRetorno.Count>0) column.Item().Text(C("Avalie ações de retorno para clientes sem atendimento no período.","Consider re-engagement for customers without visits in the period."));
                    if(d.TotalAgendamentos==0) column.Item().Text(C("Não há movimento suficiente para avaliar tendências.","There is insufficient activity to assess trends."));
                }
                break;
            default: throw new ArgumentOutOfRangeException(nameof(tipo));
        }
    }

    private static void ComporIndicadores(
        IContainer container,
        IReadOnlyList<(string Rotulo, string Valor)> indicadores)
    {
        container.Row(row =>
        {
            row.Spacing(8);

            foreach (var indicador in indicadores)
            {
                row.RelativeItem()
                    .Border(1)
                    .BorderColor(CorBorda)
                    .Background(CorFundoSuave)
                    .Padding(10)
                    .Column(column =>
                    {
                        column.Spacing(4);
                        column.Item().Text(indicador.Rotulo)
                            .FontSize(8)
                            .FontColor(CorTextoSecundario);
                        column.Item().Text(indicador.Valor)
                            .FontSize(11)
                            .SemiBold()
                            .FontColor(CorPrimaria);
                    });
            }
        });
    }

    private static void ComporCabecalhoTabela(TableDescriptor table, params string[] titulos)
    {
        table.Header(header =>
        {
            foreach (var titulo in titulos)
            {
                header.Cell()
                    .Background(CorPrimaria)
                    .PaddingVertical(7)
                    .PaddingHorizontal(6)
                    .Text(L(titulo))
                    .FontSize(8)
                    .SemiBold()
                    .FontColor(Colors.White);
            }
        });
    }

    private static IContainer CelulaTabela(IContainer container)
    {
        return container
            .BorderBottom(1)
            .BorderColor(CorBorda)
            .PaddingVertical(6)
            .PaddingHorizontal(6);
    }

    private static void ComporEstadoVazio(IContainer container, string mensagem)
    {
        container
            .Border(1)
            .BorderColor(CorBorda)
            .Background(CorFundoSuave)
            .Padding(18)
            .AlignCenter()
            .Text(L(mensagem))
            .FontColor(CorTextoSecundario);
    }

    private static void ComporRodape(IContainer container)
    {
        container.Row(row =>
        {
            row.RelativeItem().Text($"{(IsEnglish ? "Generated on" : "Gerado em")} {DateTime.Now.ToString(IsEnglish ? "MM/dd/yyyy HH:mm" : "dd/MM/yyyy HH:mm")}")
                .FontSize(8)
                .FontColor(CorTextoSecundario);
            row.AutoItem().Text(text =>
            {
                text.DefaultTextStyle(style => style.FontSize(8).FontColor(CorTextoSecundario));
                text.Span(IsEnglish ? "Page " : "Página ");
                text.CurrentPageNumber();
                text.Span(IsEnglish ? " of " : " de ");
                text.TotalPages();
            });
        });
    }

    private static string ObterTitulo(TipoRelatorio tipo)
    {
        return tipo switch
        {
            TipoRelatorio.RESUMO_FINANCEIRO => L("Resumo financeiro mensal"),
            TipoRelatorio.SERVICOS_MAIS_REALIZADOS => L("Serviços mais realizados"),
            TipoRelatorio.AGENDA_MENSAL => L("Agenda mensal"),
            TipoRelatorio.COMPARATIVO_FINANCEIRO => Texto("Comparativo financeiro", "Financial comparison"),
            TipoRelatorio.RECORRENCIA_CLIENTES => Texto("Recorrência de clientes", "Customer recurrence"),
            TipoRelatorio.CLIENTES_SEM_RETORNO => Texto("Clientes sem retorno", "Customers without return"),
            TipoRelatorio.PERDAS_FINANCEIRAS => Texto("Perdas financeiras", "Canceled service value"),
            TipoRelatorio.PROJECAO_FATURAMENTO => Texto("Projeção de faturamento", "Revenue projection"),
            TipoRelatorio.RANKING_CLIENTES => Texto("Ranking de clientes", "Customer ranking"),
            TipoRelatorio.FATURAMENTO_SERVICO => Texto("Faturamento por serviço", "Revenue by service"),
            TipoRelatorio.HORARIOS_DEMANDA => Texto("Horários de maior demanda", "Peak demand"),
            TipoRelatorio.DESEMPENHO_GERAL => Texto("Desempenho geral", "Business performance"),
            TipoRelatorio.NEXO_INSIGHTS => Texto("Nexo Insights", "Nexo Insights"),
            TipoRelatorio.SITUACAO_PAGAMENTOS => Texto("Situação dos pagamentos", "Payment status"),
            _ => throw new ArgumentOutOfRangeException(nameof(tipo))
        };
    }

    private static string ObterDescricao(TipoRelatorio tipo)
    {
        return tipo switch
        {
            TipoRelatorio.RESUMO_FINANCEIRO =>
                "Valores calculados somente a partir de atendimentos concluídos.",
            TipoRelatorio.SERVICOS_MAIS_REALIZADOS =>
                "Ranking por quantidade de atendimentos concluídos no período.",
            TipoRelatorio.AGENDA_MENSAL =>
                "Visão consolidada de todos os agendamentos e seus status.",
            TipoRelatorio.PERDAS_FINANCEIRAS => Texto("Valor bruto dos serviços cancelados, sem deduzir horários preenchidos novamente.", "Gross canceled service value, excluding replacement analysis."),
            TipoRelatorio.PROJECAO_FATURAMENTO => Texto("Estimativa baseada em reservas futuras, sem garantia de recebimento.", "Estimate based on future bookings, not guaranteed receipts."),
            _ => Texto("Indicadores calculados a partir dos registros do período selecionado.", "Indicators calculated from records in the selected period.")
        };
    }

    private static string FormatarMoeda(decimal valor)
    {
        return IsEnglish ? $"BRL {valor.ToString("N2", NumeroCulture)}" : valor.ToString("C", CulturaBrasil);
    }

    private static string FormatarStatus(string status)
    {
        return status.Trim().ToUpperInvariant() switch
        {
            "AGENDADO" => L("Agendado"),
            "CONCLUIDO" => L("Concluído"),
            "CANCELADO" => L("Cancelado"),
            _ => status
        };
    }
}
