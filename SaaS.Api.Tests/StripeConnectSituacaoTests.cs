using System.Text.Json;
using SaaS.Api.Services;
using Xunit;
namespace SaaS.Api.Tests;
public class StripeConnectSituacaoTests
{
 [Fact] public void InformaPendenciaSemLiberarRecebimentos(){
   using var doc=JsonDocument.Parse("""{"configuration":{"merchant":{"capabilities":{"card_payments":{"status":"inactive"},"stripe_balance":{"payouts":{"status":"inactive"}}}}},"requirements":{"entries":[{"awaiting_action_from":"user","description":"dados privados"}]}}""");
   var status=StripeConnectSituacao.Ler(doc.RootElement);
   Assert.Equal("ACAO_NECESSARIA",status.Estado);Assert.Equal(1,status.PendenciasTitular);Assert.False(status.RepassesAtivos);
 }
 [Fact] public void IdentificaAnalise(){
   using var doc=JsonDocument.Parse("""{"configuration":{"merchant":{"capabilities":{"card_payments":{"status":"pending"},"stripe_balance":{"payouts":{"status":"pending"}}}}},"requirements":{"entries":[{"awaiting_action_from":"stripe"}]}}""");
   Assert.Equal("EM_ANALISE",StripeConnectSituacao.Ler(doc.RootElement).Estado);
 }
 [Fact] public void IdentificaContaHabilitada(){
   using var doc=JsonDocument.Parse("""{"configuration":{"merchant":{"capabilities":{"card_payments":{"status":"active"},"stripe_balance":{"payouts":{"status":"active"}}}}},"requirements":{"entries":[]}}""");
   var status=StripeConnectSituacao.Ler(doc.RootElement);Assert.Equal("HABILITADA",status.Estado);Assert.True(status.CartaoAtivo);Assert.True(status.RepassesAtivos);
 }
 [Fact] public void FalhaDeConsultaNaoEquivaleAAnalise(){
   using var doc=JsonDocument.Parse("{}");Assert.Equal("CONSULTA_INDISPONIVEL",StripeConnectSituacao.Ler(doc.RootElement).Estado);
 }
}
