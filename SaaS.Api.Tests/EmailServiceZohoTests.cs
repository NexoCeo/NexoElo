using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SaaS.Application.Exceptions;
using SaaS.Infrastructure.Services;
using Xunit;

namespace SaaS.Api.Tests;
public class EmailServiceZohoTests
{
    private sealed record Request(string Url, string? Auth, string? Body);
    private sealed class Handler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public List<Request> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(new Request(request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content == null ? null : await request.Content.ReadAsStringAsync(ct)));
            return _responses.Dequeue();
        }
    }
    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Token(string token = "test-access")
        => Json("{\"access_token\":\"" + token + "\",\"expires_in\":3600}");
    private static HttpResponseMessage Aceito()
        => Json("{\"status\":{\"code\":200},\"data\":{\"messageId\":\"12345\"}}");

    private static EmailService Criar(Handler handler, string? from = "contato@example.com")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["Zoho:ClientId"]="test-client", ["Zoho:ClientSecret"]="test-secret",
            ["Zoho:RefreshToken"]="test-refresh", ["Zoho:AccountId"]="123456",
            ["Zoho:From"]=from, ["Zoho:AccountsUrl"]="https://accounts.zoho.com",
            ["Zoho:ApiUrl"]="https://mail.zoho.com"
        }).Build();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f=>f.CreateClient("ZohoMail")).Returns(()=>new HttpClient(handler, disposeHandler:false));
        return new EmailService(config, factory.Object, NullLogger<EmailService>.Instance);
    }

    [Fact]
    public async Task EnviaCodigoPorHttpsEReutilizaTokenParaCredenciais()
    {
        var handler = new Handler(Token(), Aceito(), Aceito());
        var service = Criar(handler);
        await service.EnviarCodigoAsync("usuario@example.com", "012345", "Usuario Teste");
        await service.EnviarCredenciaisProfissionalAsync("profissional@example.com","profissional@example.com","SenhaTemporaria9!","Profissional");
        Assert.Equal(3,handler.Requests.Count);
        var auth=handler.Requests[0];
        Assert.Equal("https://accounts.zoho.com/oauth/v2/token", auth.Url);
        Assert.Contains("grant_type=refresh_token",auth.Body);
        Assert.Contains("client_id=test-client",auth.Body);
        Assert.Contains("client_secret=test-secret",auth.Body);
        Assert.Contains("refresh_token=test-refresh",auth.Body);
        Assert.Null(auth.Auth);
        var send=handler.Requests[1];
        Assert.Equal("https://mail.zoho.com/api/accounts/123456/messages",send.Url);
        Assert.Equal("Zoho-oauthtoken test-access",send.Auth);
        using var doc=JsonDocument.Parse(send.Body!);
        var root=doc.RootElement;
        Assert.Equal("contato@example.com",root.GetProperty("fromAddress").GetString());
        Assert.Equal("usuario@example.com",root.GetProperty("toAddress").GetString());
        Assert.Equal("Código de recuperação de senha",root.GetProperty("subject").GetString());
        Assert.Equal("html",root.GetProperty("mailFormat").GetString());
        Assert.Contains("012345",root.GetProperty("content").GetString());
        using var doc2=JsonDocument.Parse(handler.Requests[2].Body!);
        Assert.Contains("SenhaTemporaria9!",doc2.RootElement.GetProperty("content").GetString());
        Assert.Equal("Zoho-oauthtoken test-access",handler.Requests[2].Auth);
    }

    [Fact]
    public async Task RenovaTokenUmaVezDepoisDe401()
    {
        var handler=new Handler(Token("old"),Json("{}",HttpStatusCode.Unauthorized),Token("new"),Aceito());
        await Criar(handler).EnviarCodigoAsync("usuario@example.com","012345","Usuario");
        Assert.Equal(4,handler.Requests.Count);
        Assert.Equal("Zoho-oauthtoken old",handler.Requests[1].Auth);
        Assert.Equal("Zoho-oauthtoken new",handler.Requests[3].Auth);
    }

    [Fact]
    public async Task RefreshRevogadoRetornaCodigoSemExporCredenciais()
    {
        var handler=new Handler(Json("{\"error\":\"invalid_code\"}"));
        var ex=await Assert.ThrowsAsync<EmailEnvioException>(()=>Criar(handler).EnviarCodigoAsync("usuario@example.com","012345","Usuario"));
        Assert.Equal("zoho_invalid_refresh_token",ex.Codigo);
        Assert.DoesNotContain("test-secret",ex.ToString());
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(403,"zoho_forbidden")]
    [InlineData(429,"zoho_rate_limit")]
    [InlineData(500,"zoho_unavailable")]
    public async Task ErrosHttpNaoSaoReenviados(int status,string codigo)
    {
        var handler=new Handler(Token(),Json("{}",(HttpStatusCode)status));
        var ex=await Assert.ThrowsAsync<EmailEnvioException>(()=>Criar(handler).EnviarCodigoAsync("usuario@example.com","012345","Usuario"));
        Assert.Equal(codigo,ex.Codigo);
        Assert.Equal(2,handler.Requests.Count);
    }

    [Fact]
    public async Task StatusInternoDeFalhaNaoETratadoComoSucesso()
    {
        var handler=new Handler(Token(),Json("{\"status\":{\"code\":500},\"data\":{\"moreInfo\":\"internal error\"}}"));
        var ex=await Assert.ThrowsAsync<EmailEnvioException>(()=>Criar(handler).EnviarCodigoAsync("usuario@example.com","012345","Usuario"));
        Assert.Equal("zoho_unavailable",ex.Codigo);
    }

    [Fact]
    public async Task ConfiguracaoAusenteNaoFazRequisicao()
    {
        var handler=new Handler();
        var ex=await Assert.ThrowsAsync<EmailEnvioException>(()=>Criar(handler,null).EnviarCodigoAsync("usuario@example.com","012345","Usuario"));
        Assert.Equal("zoho_configuration",ex.Codigo);
        Assert.Empty(handler.Requests);
    }
}
