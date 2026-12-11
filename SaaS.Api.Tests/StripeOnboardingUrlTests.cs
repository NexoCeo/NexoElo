using SaaS.Api.Services;
using Xunit;
namespace SaaS.Api.Tests;
public class StripeOnboardingUrlTests
{
    [Theory]
    [InlineData("https://accounts.stripe.com/r/acct_teste#alu_test_exemplo")]
    [InlineData("https://connect.stripe.com/setup/c/acct_teste/exemplo")]
    public void AceitaHostsOficiais(string url)
    {
        Assert.True(StripeOnboardingUrl.TentarValidar(url,out var destino,out var motivo));
        Assert.Equal(url,destino!.AbsoluteUri);
        Assert.Equal("OK",motivo);
    }
    [Theory]
    [InlineData(null)]
    [InlineData("http://accounts.stripe.com/r/acct_teste")]
    [InlineData("https://accounts.stripe.com.evil.example/r/acct_teste")]
    [InlineData("https://accounts.stripe.com@evil.example/r/acct_teste")]
    [InlineData("https://user@connect.stripe.com/setup")]
    [InlineData("https://connect.stripe.com:8443/setup")]
    public void RejeitaLinksInvalidos(string? url)
    {
        Assert.False(StripeOnboardingUrl.TentarValidar(url,out var destino,out _));
        Assert.Null(destino);
    }
}
