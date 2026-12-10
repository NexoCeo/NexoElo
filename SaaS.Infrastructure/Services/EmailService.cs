using System.Text.Encodings.Web;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SaaS.Application.Exceptions;
using SaaS.Application.Interfaces.Services;

namespace SaaS.Infrastructure.Services
{
    public sealed class EmailService : IEmailService
    {
        private readonly IConfiguration _config;
        private readonly IHttpClientFactory _http;
        private readonly ILogger<EmailService> _logger;
        private readonly SemaphoreSlim _tokenLock = new(1, 1);
        private string? _accessToken;
        private DateTimeOffset _tokenExpiraEm;

        public EmailService(IConfiguration config, IHttpClientFactory http, ILogger<EmailService> logger)
        {
            _config = config;
            _http = http;
            _logger = logger;
        }

        public Task EnviarCodigoAsync(string destino, string codigo, string nomeUsuario)
        {
            var nomeSeguro = HtmlEncoder.Default.Encode(nomeUsuario);
            var codigoSeguro = HtmlEncoder.Default.Encode(codigo);
            var corpo = $@"
                <html>
                  <body style=""font-family: Arial, sans-serif; padding: 20px; background-color: #f4f6fa; color: #333;"">
                    <div style=""max-width: 600px; margin: auto; background-color: #ffffff; padding: 30px; border-radius: 10px; box-shadow: 0 4px 10px rgba(0,0,0,0.05);"">
                      <h2 style=""color: #4169E1; font-size: 24px; margin-bottom: 20px;"">Recuperação de Senha</h2>
                      <p style=""font-size: 16px;"">Olá, {nomeSeguro}!</p>
                      <p style=""font-size: 16px;"">Você solicitou a recuperação de sua senha. Aqui está seu código:</p>
                      <h1 style=""color: #ffffff; background-color: #4169E1; padding: 15px 30px; display: inline-block; border-radius: 8px; letter-spacing: 2px; font-size: 28px;"">{codigoSeguro}</h1>
                      <p style=""font-size: 14px; margin-top: 20px;"">Este código é válido por <strong>10 minutos</strong>.</p>
                      <p style=""font-size: 14px;"">Se você não solicitou isso, apenas ignore este e-mail.</p>
                      <hr style=""margin: 30px 0; border: none; border-top: 1px solid #ddd;"" />
                      <p style=""font-size: 14px; display: flex; align-items: center;"">
                        <img src=""https://raw.githubusercontent.com/joaogentelucio/teste-app/master/src/assets/logo.png"" alt=""Logo"" style=""height: 24px; margin-right: 8px; vertical-align: middle;"">
                        <strong>Equipe App</strong>
                      </p>
                    </div>
                  </body>
                </html>";

            return EnviarAsync(
                destino,
                "Código de recuperação de senha",
                corpo);
        }

        public Task EnviarCredenciaisProfissionalAsync(
            string destino,
            string emailProfissional,
            string senhaTemporaria,
            string nomeProfissional)
        {
            var nomeSeguro = HtmlEncoder.Default.Encode(nomeProfissional);
            var emailSeguro = HtmlEncoder.Default.Encode(emailProfissional);
            var senhaSegura = HtmlEncoder.Default.Encode(senhaTemporaria);
            var corpo = $@"
                <html>
                  <body style=""font-family: Arial, sans-serif; padding: 20px; background-color: #f4f6fa; color: #111827;"">
                    <div style=""max-width: 600px; margin: auto; background-color: #ffffff; padding: 30px; border-radius: 10px; border: 1px solid #d9dee7;"">
                      <h2 style=""color: #2563eb; font-size: 24px; margin-bottom: 20px;"">Seu acesso profissional</h2>
                      <p style=""font-size: 16px;"">Ola, {nomeSeguro}!</p>
                      <p style=""font-size: 16px;"">Uma empresa criou seu cadastro profissional no NexoCEO.</p>
                      <div style=""margin: 24px 0; padding: 20px; background-color: #f7f8fa; border: 1px solid #d9dee7; border-radius: 8px;"">
                        <p style=""margin: 0 0 12px;""><strong>E-mail:</strong> {emailSeguro}</p>
                        <p style=""margin: 0;""><strong>Senha temporaria:</strong> {senhaSegura}</p>
                      </div>
                      <p style=""font-size: 14px;"">Use essas credenciais para acessar o sistema. Por seguranca, altere sua senha apos o primeiro acesso.</p>
                      <hr style=""margin: 30px 0; border: none; border-top: 1px solid #ddd;"" />
                      <p style=""font-size: 14px;""><strong>Equipe NexoCEO</strong></p>
                    </div>
                  </body>
                </html>";

            return EnviarAsync(destino, "Seu acesso profissional ao NexoCEO", corpo);
        }


        private async Task EnviarAsync(string destino, string assunto, string corpoHtml)
        {
            var etapa = "configuracao";
            try
            {
                var from = EmailValido(Obrigatoria("From"));
                var to = EmailValido(destino);
                var accountId = Obrigatoria("AccountId");
                if (!accountId.All(char.IsAsciiDigit))
                    throw Falha("zoho_configuration", "Zoho:AccountId deve conter somente digitos.");

                var api = BaseUrl("ApiUrl", "https://mail.zoho.com", "mail");
                // Validate all required OAuth settings before starting network I/O.
                _ = Obrigatoria("ClientId");
                _ = Obrigatoria("ClientSecret");
                _ = Obrigatoria("RefreshToken");
                _ = BaseUrl("AccountsUrl", "https://accounts.zoho.com", "accounts");

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var client = _http.CreateClient("ZohoMail");

                etapa = "oauth";
                var token = await ObterTokenAsync(client, null, timeout.Token);
                etapa = "envio";
                using var primeira = await EnviarMensagemAsync(client, api, accountId, token, from, to, assunto, corpoHtml, timeout.Token);
                if (primeira.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Retry only after an explicit HTTP 401 rejection. Never retry ambiguous
                    // network timeouts, because the provider may already have sent the email.
                    etapa = "oauth";
                    token = await ObterTokenAsync(client, token, timeout.Token);
                    etapa = "envio";
                    using var segunda = await EnviarMensagemAsync(client, api, accountId, token, from, to, assunto, corpoHtml, timeout.Token);
                    await VerificarEnvioAsync(segunda, timeout.Token);
                }
                else
                {
                    await VerificarEnvioAsync(primeira, timeout.Token);
                }
                _logger.LogInformation("Zoho Mail API: mensagem aceita para envio.");
            }
            catch (EmailEnvioException ex)
            {
                _logger.LogWarning("Zoho Mail API: falha na etapa {Etapa}; codigo {Codigo}.", etapa, ex.Codigo);
                throw;
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Zoho Mail API: timeout na etapa {Etapa}.", etapa);
                throw Falha("zoho_timeout", "Tempo limite excedido na comunicacao HTTPS com o Zoho.");
            }
            catch (HttpRequestException)
            {
                _logger.LogWarning("Zoho Mail API: falha de rede na etapa {Etapa}.", etapa);
                throw Falha("zoho_connection", "Nao foi possivel conectar a API HTTPS do Zoho.");
            }
            catch (JsonException)
            {
                _logger.LogWarning("Zoho Mail API: resposta JSON invalida na etapa {Etapa}.", etapa);
                throw Falha("zoho_response", "Resposta inesperada da API Zoho.");
            }
            catch (Exception ex)
            {
                // Never log response bodies, message content, addresses or raw exceptions
                // from third-party transports that may contain credentials.
                _logger.LogWarning("Zoho Mail API: falha na etapa {Etapa}; tipo {Tipo}.", etapa, ex.GetType().Name);
                throw Falha("zoho_unknown", "Nao foi possivel enviar a mensagem pelo Zoho.");
            }
        }

        private async Task<string> ObterTokenAsync(HttpClient client, string? rejeitado, CancellationToken ct)
        {
            await _tokenLock.WaitAsync(ct);
            try
            {
                if (!string.IsNullOrWhiteSpace(_accessToken) && DateTimeOffset.UtcNow < _tokenExpiraEm
                    && (rejeitado == null || !string.Equals(_accessToken, rejeitado, StringComparison.Ordinal)))
                    return _accessToken;

                _accessToken = null;
                var accounts = BaseUrl("AccountsUrl", "https://accounts.zoho.com", "accounts");
                using var body = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = Obrigatoria("ClientId"),
                    ["client_secret"] = Obrigatoria("ClientSecret"),
                    ["refresh_token"] = Obrigatoria("RefreshToken")
                });
                using var request = new HttpRequestMessage(HttpMethod.Post, accounts + "/oauth/v2/token") { Content = body };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Zoho OAuth recusado: HTTP {Status}.", (int)response.StatusCode);
                    throw Falha(response.StatusCode == HttpStatusCode.TooManyRequests ? "zoho_rate_limit" : "zoho_oauth",
                        "O Zoho recusou a renovacao do token.");
                }

                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var root = json.RootElement;
                if (root.TryGetProperty("error", out var erro))
                {
                    var code = erro.ValueKind == JsonValueKind.String ? erro.GetString() : null;
                    var safeCode = code switch
                    {
                        "invalid_client" => "zoho_invalid_client",
                        "invalid_client_secret" => "zoho_invalid_client",
                        "invalid_code" => "zoho_invalid_refresh_token",
                        "invalid_grant" => "zoho_invalid_refresh_token",
                        "invalid_refresh_token" => "zoho_invalid_refresh_token",
                        "invalid_scope" => "zoho_invalid_scope",
                        "access_denied" => "zoho_access_denied",
                        _ => "zoho_oauth"
                    };
                    throw Falha(safeCode, "O Zoho recusou as credenciais OAuth.");
                }
                if (!root.TryGetProperty("access_token", out var token) || token.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(token.GetString()))
                    throw Falha("zoho_oauth", "O Zoho nao retornou um token de acesso.");

                int segundos = 3600;
                if (root.TryGetProperty("expires_in", out var expires))
                {
                    if (expires.ValueKind == JsonValueKind.Number && expires.TryGetInt32(out var n)) segundos = n;
                    else if (expires.ValueKind == JsonValueKind.String && int.TryParse(expires.GetString(), out var s)) segundos = s;
                }
                if (segundos <= 0) throw Falha("zoho_oauth", "O Zoho retornou token expirado.");
                _accessToken = token.GetString()!;
                _tokenExpiraEm = DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, Math.Min(segundos, 3600) - 60));
                _logger.LogInformation("Zoho OAuth: token de acesso renovado.");
                return _accessToken;
            }
            finally { _tokenLock.Release(); }
        }

        private static async Task<HttpResponseMessage> EnviarMensagemAsync(HttpClient client, string api,
            string accountId, string token, string from, string to, string assunto, string corpo, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, api + "/api/accounts/" + accountId + "/messages");
            request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = JsonContent.Create(new
            {
                fromAddress = from, toAddress = to, subject = assunto,
                content = corpo, mailFormat = "html", encoding = "UTF-8"
            });
            return await client.SendAsync(request, ct);
        }

        private async Task VerificarEnvioAsync(HttpResponseMessage response, CancellationToken ct)
        {
            var http = (int)response.StatusCode;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Zoho Mail recusou envio: HTTP {Status}.", http);
                throw Falha(CodigoStatus(http), "A API Zoho recusou o envio.");
            }
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = json.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object
                || !status.TryGetProperty("code", out var value) || value.ValueKind != JsonValueKind.Number
                || !value.TryGetInt32(out var code))
                throw Falha("zoho_response", "Resposta de envio sem status valido.");
            if (code is not (200 or 201))
            {
                _logger.LogWarning("Zoho Mail recusou envio: HTTP {Status}; codigo API {ApiStatus}.", http, code);
                throw Falha(CodigoStatus(code), "A API Zoho recusou o envio.");
            }
            if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("messageId", out var id)
                || (id.ValueKind != JsonValueKind.String && id.ValueKind != JsonValueKind.Number)
                || string.IsNullOrWhiteSpace(id.ToString()))
                throw Falha("zoho_response", "Resposta de envio sem identificador da mensagem.");
        }

        private static string CodigoStatus(int status) => status switch
        {
            400 => "zoho_bad_request",
            401 => "zoho_authentication",
            403 => "zoho_forbidden",
            404 => "zoho_account_not_found",
            429 => "zoho_rate_limit",
            >= 500 => "zoho_unavailable",
            _ => "zoho_rejected"
        };

        private string Obrigatoria(string name)
        {
            var value = _config["Zoho:" + name];
            if (string.IsNullOrWhiteSpace(value))
                throw Falha("zoho_configuration", "Configuracao obrigatoria ausente: Zoho:" + name + ".");
            return value.Trim();
        }

        private string BaseUrl(string name, string fallback, string prefix)
        {
            var configured = _config["Zoho:" + name];
            var value = string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || !uri.IsDefaultPort || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0
                || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw Falha("zoho_configuration", "URL HTTPS invalida: Zoho:" + name + ".");

            // Restrict credential-bearing requests to official Zoho hosts.
            var suffixes = new[] { "com", "eu", "in", "com.au", "jp", "ca", "sa", "com.cn" };
            if (!suffixes.Any(suffix => string.Equals(uri.Host, prefix + ".zoho." + suffix, StringComparison.OrdinalIgnoreCase)))
                throw Falha("zoho_configuration", "Dominio Zoho invalido: Zoho:" + name + ".");
            return uri.GetLeftPart(UriPartial.Authority);
        }

        private static string EmailValido(string email)
        {
            if (!MailAddress.TryCreate(email, out var address) || !string.Equals(address.Address, email.Trim(), StringComparison.Ordinal))
                throw Falha("zoho_configuration", "Endereco de e-mail invalido.");
            return address.Address;
        }

        private static EmailEnvioException Falha(string code, string message)
            => new(code, message, new InvalidOperationException(message));
    }
}
