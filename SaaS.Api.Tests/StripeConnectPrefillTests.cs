using SaaS.Api.Services;
using System.Text.Json;
using Xunit;
namespace SaaS.Api.Tests;
public class StripeConnectPrefillTests
{
 [Fact] public void EmpresaUsaRazaoSocialSemInventarRepresentante(){
  var json=JsonSerializer.Serialize(StripeConnectPrefill.Criar("Empresa Ltda","contato@example.com","27999999999","12345678000195","Marca","EMPRESA","PJ"));
  Assert.Contains("\"registered_name\":\"Empresa Ltda\"",json);Assert.Contains("\"type\":\"br_cnpj\"",json);
  using var parsed=JsonDocument.Parse(json);Assert.Equal("+5527999999999",parsed.RootElement.GetProperty("contact_phone").GetString());
  Assert.DoesNotContain("individual",json);Assert.DoesNotContain("tos",json);
 }
 [Fact] public void AutonomoNaoConfundeFantasiaComNomeCivil(){
  var json=JsonSerializer.Serialize(StripeConnectPrefill.Criar("Barbearia","a@example.com",null,"12345678909",null,"AUTONOMO","PF"));
  Assert.Contains("\"type\":\"br_cpf\"",json);Assert.DoesNotContain("given_name",json);Assert.DoesNotContain("surname",json);
 }
 [Fact] public void ImpedeDivergenciaFiscal()=>Assert.Throws<ArgumentException>(()=>StripeConnectPrefill.Criar(null,null,null,"12345678909",null,"AUTONOMO","PJ"));
}
