using System.Net;
using SaaS.Api.Services;
using Xunit;
namespace SaaS.Api.Tests;
public class StripeConnectConsultaTests
{
    [Fact] public async Task PreservaCodigoERequestSemExporCorpo()
    {
        using var response=new HttpResponseMessage(HttpStatusCode.BadRequest){Content=new StringContent("""{"error":{"code":"accounts_v2_access_blocked","message":"dados privados"}}""")};
        response.Headers.Add("Request-Id","req_ABC123");
        var erro=await StripeConnectConsultaException.Criar(response);
        Assert.Equal(400,erro.Status);
        Assert.Equal("accounts_v2_access_blocked",erro.Codigo);
        Assert.Equal("req_ABC123",erro.RequestId);
        Assert.DoesNotContain("dados privados",erro.Message);
    }
    [Fact] public async Task TrataRespostaSemJson()
    {
        using var response=new HttpResponseMessage(HttpStatusCode.ServiceUnavailable){Content=new StringContent("unavailable")};
        var erro=await StripeConnectConsultaException.Criar(response);
        Assert.Equal(503,erro.Status);
        Assert.Equal("STRIPE_LISTAGEM_RECUSADA",erro.Codigo);
    }
}
