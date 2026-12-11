using SaaS.Domain.Models;
using Xunit;
namespace SaaS.Api.Tests;
public class DocumentoFiscalTests
{
    [Theory]
    [InlineData("529.982.247-25","52998224725")]
    [InlineData("11.222.333/0001-81","11222333000181")]
    [InlineData("12.ABC.345/01DE-35","12ABC34501DE35")]
    [InlineData("",null)]
    public void NormalizaDocumento(string entrada,string? esperado) => Assert.Equal(esperado,DocumentoFiscal.Normalizar(entrada));
    [Theory]
    [InlineData("111.111.111-11")]
    [InlineData("529.982.247-26")]
    [InlineData("11.111.111/1111-11")]
    [InlineData("123")]
    public void RejeitaDocumentoInvalido(string entrada) => Assert.Throws<ArgumentException>(()=>DocumentoFiscal.Normalizar(entrada));
}
