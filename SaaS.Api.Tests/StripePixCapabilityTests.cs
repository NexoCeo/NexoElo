using System.Text.Json;
using SaaS.Api.Services;
using Xunit;
namespace SaaS.Api.Tests;
public class StripePixCapabilityTests
{
 [Theory]
 [InlineData("active",true,"ATIVO")]
 [InlineData("pending",true,"EM_ANALISE")]
 [InlineData("inactive",true,"ACAO_NECESSARIA")]
 [InlineData("inactive",false,"NAO_SOLICITADO")]
 [InlineData("unrequested",false,"NAO_SOLICITADO")]
 public void InterpretaStatusReal(string status,bool requested,string esperado)
 {
  using var doc=JsonDocument.Parse(JsonSerializer.Serialize(new {id="pix_payments",account="acct_teste",status,requested}));
  Assert.Equal(esperado,StripePixCapability.Ler(doc.RootElement,"acct_teste"));
  Assert.Equal("CONSULTA_INDISPONIVEL",StripePixCapability.Ler(doc.RootElement,"acct_outro"));
 }
 [Fact] public void PixNaoLiberadoNaoDesabilitaCartao()
 {
  var conta=new StripeConnectSituacao("HABILITADA",true,false,true,0,0,true);
  var estado=conta.ComPix("CONSULTA_INDISPONIVEL");
  Assert.True(estado.CartaoAtivo);Assert.False(estado.PixAtivo);
  Assert.True(conta.ComPix("ATIVO").PixAtivo);
 }
}
