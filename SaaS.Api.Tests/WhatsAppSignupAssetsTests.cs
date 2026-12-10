using System.Text.Json;
using SaaS.Api.Services;
using Xunit;

namespace SaaS.Api.Tests;
public class WhatsAppSignupAssetsTests
{
    [Fact] public void AceitaWabaLegada()=>Assert.Equal(new[]{"123"},WhatsAppSignupAssets.Contas("123",null));
    [Fact] public void AceitaContasV5SemDuplicidade()=>Assert.Equal(new[]{"123","456"},WhatsAppSignupAssets.Contas(null,new[]{"123","456","123"}));
    [Fact] public void RejeitaIdentificadorInvalido()=>Assert.Empty(WhatsAppSignupAssets.Contas(null,new[]{"123","../456"}));
    [Theory]
    [InlineData("{\"is_on_biz_app\":true,\"platform_type\":\"CLOUD_API\"}",true)]
    [InlineData("{\"is_on_biz_app\":false,\"platform_type\":\"CLOUD_API\"}",false)]
    [InlineData("{\"is_on_biz_app\":true}",false)]
    public void VerificaCoexistencia(string json,bool expected)
    {using var doc=JsonDocument.Parse(json);Assert.Equal(expected,WhatsAppSignupAssets.CoexistenciaConfirmada(doc.RootElement));}
}
