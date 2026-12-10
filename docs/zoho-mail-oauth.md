# Zoho Mail REST API — configuracao
A implementacao usa HTTPS, nao utiliza SMTP e le as variaveis de ambiente do Render:
- Zoho__ClientId
- Zoho__ClientSecret
- Zoho__RefreshToken
- Zoho__AccountId
- Zoho__From (endereco simples autorizado pela conta)
- Zoho__AccountsUrl=https://accounts.zoho.com
- Zoho__ApiUrl=https://mail.zoho.com

As URLs devem corresponder ao data center da conta. A permissao de envio e ZohoMail.messages.CREATE; ZohoMail.accounts.READ permite consultar a conta durante a configuracao. O backend guarda o access token em memoria e renova antes de expirar; o refresh token e as demais credenciais permanecem exclusivamente no servidor. Nao ha fallback SMTP.

Os templates HTML e os endpoints existentes sao preservados. Os logs mostram etapa, codigo de erro seguro e status HTTP, nunca tokens, credenciais, corpo do email ou OTP. O HTTP 503 de recuperacao continua retornando o campo codigo, agora prefixado por zoho_. Um aceite da API nao comprova entrega.

Importante: a politica oficial do Zoho Mail (https://www.zoho.com/mail/help/usage-policy.html) restringe emails automatizados e transacionais; o Zoho indica CPaaS para estes casos. Confirme autorizacao/contrato aplicavel antes de uso em producao; nao contorne bloqueios ou limites do provedor. O codigo integra a API oficial de Mail, nao CPaaS.

Documentacao: https://www.zoho.com/mail/help/api/post-send-an-email.html e https://www.zoho.com/developer/oauth/web-server-apps/refresh-access-token.html.
