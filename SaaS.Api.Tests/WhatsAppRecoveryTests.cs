using System.Text.Json;
using SaaS.Api.Services;
using Xunit;

namespace SaaS.Api.Tests;
public class WhatsAppRecoveryTests
{
    [Theory]
    [InlineData("(27) 99999-1234","5527999991234")]
    [InlineData("+55 27 99999-1234","5527999991234")]
    [InlineData("27999991234","5527999991234")]
    [InlineData("2733331234",null)]
    [InlineData("27a999991234",null)]
    [InlineData("5527999991234","5527999991234")]
    public void NormalizaCelular(string input,string? esperado)
        =>Assert.Equal(esperado,WhatsAppRecoveryService.NormalizarTelefone(input));

    [Fact]
    public void TemplateAutenticacaoIncluiCodigoNoCorpoENoBotao()
    {
        using var doc=JsonDocument.Parse(JsonSerializer.Serialize(WhatsAppRecoveryService.Payload("5527999991234","012345","recuperacao_senha")));
        var root=doc.RootElement;
        Assert.Equal("whatsapp",root.GetProperty("messaging_product").GetString());
        var template=root.GetProperty("template");
        Assert.Equal("recuperacao_senha",template.GetProperty("name").GetString());
        Assert.Equal("pt_BR",template.GetProperty("language").GetProperty("code").GetString());
        var components=template.GetProperty("components");
        Assert.Equal("012345",components[0].GetProperty("parameters")[0].GetProperty("text").GetString());
        Assert.Equal("url",components[1].GetProperty("sub_type").GetString());
        Assert.Equal("012345",components[1].GetProperty("parameters")[0].GetProperty("text").GetString());
    }
}
