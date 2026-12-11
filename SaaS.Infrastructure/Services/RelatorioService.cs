using System.Globalization;
using System.Text.RegularExpressions;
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

    // Same display convention as formatPersonName in the frontend.
    private static string NormalizarNome(string? valor)
    {
        var nome = Regex.Replace(valor?.Trim() ?? "", @"\s+", " ");
        if (nome.Length == 0) return nome;
        var minusculo = nome.ToLower(CulturaBrasil);
        if (nome != nome.ToUpper(CulturaBrasil) && nome != minusculo) return nome;
        var capitalizado = Regex.Replace(minusculo, @"(^|[\s'’\-])(\p{L})",
            m => m.Groups[1].Value + m.Groups[2].Value.ToUpper(CulturaBrasil));
        var palavras = capitalizado.Split(' ');
        for (var i = 1; i < palavras.Length; i++)
            if (palavras[i].ToLower(CulturaBrasil) is "de" or "da" or "do" or "das" or "dos" or "e")
                palavras[i] = palavras[i].ToLower(CulturaBrasil);
        return string.Join(" ", palavras);
    }

    private static string NormalizarServicos(string valor) =>
        string.Join(" + ", valor.Split(" + ", StringSplitOptions.None).Select(NormalizarNome));

    // Operational reporting rule: completion means paid. This does not
    // change the actual gateway status or create payment transactions.
    private static string SituacaoPagamento(RelatorioAgendamentoItemModel item)
    {
        if (string.Equals(item.Status?.Trim(), "CONCLUIDO", StringComparison.OrdinalIgnoreCase))
            return "PAGO";

        return item.PagamentoStatus?.Trim().ToUpperInvariant() switch
        {
            "PAGO" => "PAGO",
            "PENDENTE" => "PENDENTE",
            "FALHOU" => "FALHOU",
            "REEMBOLSADO" => "REEMBOLSADO",
            _ => "SEM_REGISTRO"
        };
    }

    private static decimal? ValorConsideradoPagamento(RelatorioAgendamentoItemModel item)
    {
        // Only use a recorded amount as paid when its payment is actually
        // marked paid. Otherwise use the service value for completed visits.
        if (string.Equals(item.Status?.Trim(), "CONCLUIDO", StringComparison.OrdinalIgnoreCase))
            return string.Equals(item.PagamentoStatus?.Trim(), "PAGO", StringComparison.OrdinalIgnoreCase)
                ? item.PagamentoValor ?? item.Valor : item.Valor;
        return item.PagamentoValor;
    }

    private static string RotuloPagamento(string status) => status switch
    {
        "PAGO" => Texto("Pago", "Paid"),
        "PENDENTE" => Texto("Pendente", "Pending"),
        "FALHOU" => Texto("Falhou", "Failed"),
        "REEMBOLSADO" => Texto("Reembolsado", "Refunded"),
        _ => Texto("Sem pagamento registrado", "No payment recorded")
    };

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
            column.Item().Text(ObterTitulo(tipo))
                .FontSize(22)
                .SemiBold()
                .FontColor(CorPrimaria);
            column.Item().Text(NormalizarNome(dados.ResponsavelNome))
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

            ComporAnalitico(column, dados, tipo);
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
            (L("Mais realizado"), maisRealizado is null ? L("Sem dados") : NormalizarServicos(maisRealizado.Nome)),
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
                table.Cell().Element(CelulaTabela).Text(NormalizarServicos(servico.Nome));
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
                table.Cell().Element(CelulaTabela).Text(NormalizarNome(item.ClienteNome));
                table.Cell().Element(CelulaTabela).Text(NormalizarNome(item.PrestadorNome));
                table.Cell().Element(CelulaTabela).Text(NormalizarServicos(item.ServicoNome));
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
        void Secao(string pt, string en) => column.Item().Text(C(pt,en)).FontSize(13).SemiBold();
        void Valores(IEnumerable<RelatorioAgendamentoItemModel> items)
        {
            var lista = items.ToList();
            Indicadores((L("Atendimentos"),N(lista.Count)),(L("Valor"),FormatarMoeda(lista.Sum(a=>a.Valor))));
            T([L("Data"),L("Cliente"),L("Serviço"),L("Valor")],lista.Select(a=>new[]{Data(a.DataAgendamento),NormalizarNome(a.ClienteNome),NormalizarServicos(a.ServicoNome),FormatarMoeda(a.Valor)}));
        }
        switch(tipo)
        {
            case TipoRelatorio.FINANCEIRO:
                Secao("Resumo financeiro","Financial summary");
                ComporResumoFinanceiro(column,d);
                Secao("Perdas financeiras","Canceled service value");
                column.Item().Text(C("Valor bruto dos serviços cancelados; não representa perda líquida.","Gross canceled service value; not net loss."));
                Valores(cancelados);
                Secao("Projeção de faturamento","Revenue projection");
                column.Item().Text(C("Estimativa de agendamentos futuros no período, sem garantia de recebimento.","Estimate from future bookings in the period, not guaranteed receipts."));
                Valores(futuros);
                Secao("Situação dos pagamentos","Payment status");
                column.Item().Text(C("Atendimentos concluídos são considerados pagos neste relatório. Sem confirmação de pagamento, utiliza-se o valor do serviço; a classificação não comprova recebimento pela Asaas.", "Completed appointments count as paid in this report. Without confirmed payment, the service value is used; this classification does not prove receipt via Asaas.")).FontSize(8).FontColor(CorTextoSecundario);
                T([L("Status"),L("Atendimentos"),C("Valor considerado","Reported amount")],
                    d.Agendamentos.GroupBy(SituacaoPagamento)
                        .OrderBy(g => g.Key == "PAGO" ? 0 : 1).ThenBy(g => g.Key)
                        .Select(g => new[]{RotuloPagamento(g.Key),N(g.Count()),
                            g.Any(a=>ValorConsideradoPagamento(a).HasValue)
                                ? FormatarMoeda(g.Sum(a=>ValorConsideradoPagamento(a)??0)) : L("Sem dados")}));
                var divergencias = concluidos.Where(a => a.PagamentoStatus?.Trim().ToUpperInvariant() is "PENDENTE" or "FALHOU" or "REEMBOLSADO").ToList();
                if (divergencias.Count > 0)
                {
                    Secao("Divergências de pagamento registrado","Recorded payment discrepancies");
                    T([L("Status"),L("Atendimentos"),C("Valor registrado","Recorded amount")],
                        divergencias.GroupBy(a => a.PagamentoStatus.Trim().ToUpperInvariant()).Select(g => new[]{
                            RotuloPagamento(g.Key),N(g.Count()),
                            g.Any(a=>a.PagamentoValor.HasValue)?FormatarMoeda(g.Sum(a=>a.PagamentoValor??0)):L("Sem dados")}));
                }
                break;
            case TipoRelatorio.SERVICOS:
                Secao("Serviços mais realizados","Most performed services");
                ComporServicosMaisRealizados(column,d);
                Secao("Faturamento por serviço","Revenue by service");
                T([L("Serviço"),L("Execuções"),L("Faturamento")],d.Servicos.OrderByDescending(a=>a.Faturamento).Select(a=>new[]{NormalizarServicos(a.Nome),N(a.QuantidadeConcluida),FormatarMoeda(a.Faturamento)}));
                break;
            case TipoRelatorio.AGENDA_E_OCUPACAO:
                Secao("Agenda do período","Calendar by period");
                ComporAgendaMensal(column,d);
                Secao("Horários de maior demanda","Peak demand");
                T([C("Dia da semana","Weekday"),C("Hora","Hour"),L("Atendimentos")],d.Agendamentos.GroupBy(a=>(a.DataAgendamento.DayOfWeek,a.DataAgendamento.Hour)).OrderByDescending(g=>g.Count()).Select(g=>new[]{NumeroCulture.DateTimeFormat.GetDayName(g.Key.DayOfWeek),g.Key.Hour.ToString("D2")+":00",N(g.Count())}));
                break;
            case TipoRelatorio.CLIENTES:
                Secao("Recorrência de clientes","Customer recurrence");
                Indicadores((C("Recorrentes","Returning"),N(recorrentes.Count)),(C("Novos","New"),N(novos.Count)),(C("Sem retorno","No return"),N(semRetorno.Count)));
                T([L("Cliente"),C("Perfil","Profile"),C("Último atendimento","Last visit"),L("Concluídos")],recorrentes.Concat(novos).OrderBy(c=>c.Nome).Select(c=>new[]{NormalizarNome(c.Nome),novos.Contains(c)?C("Novo","New"):C("Recorrente","Returning"),Data(c.Ultimo),N(c.ConcluidosPeriodo)}));
                Secao("Clientes sem retorno","Customers without return");
                T([L("Cliente"),C("Último atendimento","Last visit")],semRetorno.OrderBy(c=>c.Nome).Select(c=>new[]{NormalizarNome(c.Nome),Data(c.Ultimo)}));
                Secao("Ranking de clientes","Customer ranking");
                T([L("Cliente"),L("Concluídos"),L("Faturamento")],concluidos.Where(a=>a.ClienteId.HasValue).GroupBy(a=>a.ClienteId).OrderByDescending(g=>g.Count()).Select(g=>new[]{NormalizarNome(g.First().ClienteNome),N(g.Count()),FormatarMoeda(g.Sum(a=>a.Valor))}));
                break;
            case TipoRelatorio.DESEMPENHO_GERAL:
            case TipoRelatorio.NEXO_INSIGHTS:
                Indicadores((L("Total"),N(d.TotalAgendamentos)),(L("Concluídos"),N(d.TotalConcluidos)),(L("Faturamento"),FormatarMoeda(d.FaturamentoTotal)),(L("Ticket médio"),FormatarMoeda(d.TicketMedio)));
                T([C("Indicador","Indicator"),L("Valor")],new[]{new[]{C("Taxa de cancelamento","Cancellation rate"),d.TotalAgendamentos==0?L("Sem dados"):((decimal)d.TotalCancelados/d.TotalAgendamentos).ToString("P1",NumeroCulture)},new[]{C("Valor cancelado (não é perda líquida)","Canceled value (not net loss)"),FormatarMoeda(cancelados.Sum(a=>a.Valor))},new[]{C("Clientes novos","New customers"),N(novos.Count)},new[]{C("Clientes recorrentes","Returning customers"),N(recorrentes.Count)},new[]{C("Clientes sem retorno","Customers without return"),N(semRetorno.Count)}});
                if(tipo==TipoRelatorio.DESEMPENHO_GERAL) {
                    Secao("Comparativo financeiro","Financial comparison");
                    Indicadores((C("Período anterior","Previous period"),FormatarMoeda(d.FaturamentoAnterior)),(L("Faturamento"),FormatarMoeda(d.FaturamentoTotal)),(C("Variação","Change"),d.FaturamentoAnterior==0?L("Sem dados"):((d.FaturamentoTotal-d.FaturamentoAnterior)/d.FaturamentoAnterior).ToString("P1",NumeroCulture)));
                }
                if(tipo==TipoRelatorio.NEXO_INSIGHTS) {
                    Secao("Oportunidades de melhoria","Improvement opportunities");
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

    private static string ObterTitulo(TipoRelatorio tipo) => tipo switch
    {
        TipoRelatorio.FINANCEIRO => Texto("Financeiro", "Financial"),
        TipoRelatorio.SERVICOS => Texto("Serviços", "Services"),
        TipoRelatorio.AGENDA_E_OCUPACAO => Texto("Agenda e ocupação", "Calendar and occupancy"),
        TipoRelatorio.CLIENTES => Texto("Clientes", "Customers"),
        TipoRelatorio.DESEMPENHO_GERAL => Texto("Desempenho geral", "Business performance"),
        TipoRelatorio.NEXO_INSIGHTS => "Nexo Insights",
        _ => throw new ArgumentOutOfRangeException(nameof(tipo))
    };

    private static string ObterDescricao(TipoRelatorio tipo) => tipo switch
    {
        TipoRelatorio.FINANCEIRO => Texto("Resumo, perdas, projeção de faturamento e situação dos pagamentos.", "Summary, canceled value, revenue projection and payment status."),
        TipoRelatorio.SERVICOS => Texto("Serviços mais realizados e faturamento por serviço.", "Most performed services and revenue by service."),
        TipoRelatorio.AGENDA_E_OCUPACAO => Texto("Agenda e horários de maior demanda.", "Calendar and peak demand."),
        TipoRelatorio.CLIENTES => Texto("Recorrência, clientes sem retorno e ranking de clientes.", "Recurrence, customers without return and customer ranking."),
        TipoRelatorio.DESEMPENHO_GERAL => Texto("Desempenho geral e comparativo.", "Business performance and comparison."),
        TipoRelatorio.NEXO_INSIGHTS => Texto("Análises inteligentes e oportunidades de melhoria.", "Insights and improvement opportunities."),
        _ => throw new ArgumentOutOfRangeException(nameof(tipo))
    };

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
