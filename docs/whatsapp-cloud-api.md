# WhatsApp Cloud API — implementação incremental

## Estado atual — liberação individual de modelos

Esta seção substitui as instruções históricas de bloqueio de envios abaixo. O worker de despacho verifica o modelo de cada evento na WABA vinculada ao titular, sem exigir aprovação dos cinco modelos. Modelos pendentes, rejeitados ou divergentes permanecem em PREPARADO, sem débito, e são consultados novamente após 15 minutos. Os demais podem seguir. O novo corpo da confirmação mantém cinco parâmetros posicionais e deve ser cadastrado exatamente como no WhatsAppTemplateCatalog.

### Ativação no Render

Depois de aplicar as migrations existentes (conexão, tokens, categoria, fila/consentimento, dispatch, eventos, automações por plano e período de recuperação), validar faturamento e testar a WABA/número real com webhook e consentimento:
- `WhatsApp__Enabled=true`
- `WhatsApp__AutomationPreparationEnabled=true`
- `WhatsApp__CommercialSendingEnabled=true` (chave administrativa de envio; desativada por padrão)
- `WhatsApp__TestMode__Enabled=false` para enviar a clientes consentidos, ou true para manter o único destinatário de homologação.
- `WhatsApp__DispatchAllowedUserId`: ID positivo do titular autorizado no rollout. Para liberar todos explicitamente, definir o ID como 0 e `WhatsApp__DispatchAllTenants=true`, somente após homologação. Um ID positivo tem prioridade.
- `WhatsApp__UtilityCostCeilingBrl` e `WhatsApp__MarketingCostCeilingBrl`: valores positivos revisados de acordo com os custos da Meta; o teto monetário por estabelecimento e os tokens continuam obrigatórios.

Não há alteração automática de variáveis do Render por este commit. A aprovação dos modelos não garante entrega: verificar a conta/número, billing e webhooks. O envio comercial utiliza as credenciais cifradas de cada conexão, não o token global de testes. Verificar a fila existente antes de ligar o envio, pois itens ainda elegíveis poderão ser processados. A aceitação pela Meta não equivale a entrega. Resultados incertos não são reenviados automaticamente.

## Histórico da implementação (instruções antigas)

Foi implementado o Embedded Signup no backend, troca server-side do código Meta, verificação de que o número pertence à WABA autorizada, armazenamento cifrado de credenciais por estabelecimento, atualização de preferências e recebimento de webhooks assinados com persistência idempotente. **Envios automáticos e campanhas continuam desligados**; a conexão e as configurações não significam que mensagens possam ser disparadas.

## Pré-requisitos obrigatórios

1. **Aplicar manualmente** `docs/migrations/20261019_whatsapp.sql` no PostgreSQL de produção após revisar compatibilidade com as tabelas existentes.
2. No Render configurar:
   - `WhatsApp__AppId` e `WhatsApp__ConfigurationId`: IDs públicos do aplicativo e Embedded Signup
   - `WhatsApp__AppSecret`: App Secret real da Meta (privado)
   - `WhatsApp__WebhookVerifyToken`: token aleatório da verificação de webhook
   - `WhatsApp__EncryptionKey`: base64 de **32 bytes aleatórios**, independente do App Secret e da chave JWT
   - `WhatsApp__GraphVersion`: versão atual suportada da Graph API (validar na documentação da Meta)
   - `WhatsApp__Enabled=true` **somente após** migration, credenciais e revisão de segurança
3. Configurar a URL de callback `https://nexoelo.onrender.com/api/WhatsappBusiness/webhook` e subscrever o campo `messages` na Meta.
4. Configurar domínios permitidos, URLs de redirecionamento e a configuração correta do Embedded Signup (Tech Provider).

PowerShell 5.1 para gerar WhatsApp__EncryptionKey (não publicar o resultado no GitHub):

```powershell
$bytes = New-Object byte[] 32
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($bytes)
$rng.Dispose()
[Convert]::ToBase64String($bytes)
```

**Nunca trocar a chave de criptografia sem migrar os tokens previamente cifrados.**

## Limitações a concluir

- Não há envio de templates, worker/outbox de agendamento, catálogo de templates aprovados, nem campanhas. As preferências salvas ainda não desencadeiam mensagens.
- Campos de métricas retornam zero até a agregação ser implementada; não são indicadores de consumo real ou preços Meta.
- O módulo não comprova faturamento direto por estabelecimento, verificação empresarial, elegibilidade de coexistência de número nem sincronização completa da coexistência (a assinatura por conta é solicitada no cadastro).
- Revogar o token na Meta e excluir o vínculo remoto exige fluxo separado; hoje desconectar remove apenas a conexão armazenada no NexoElo.
- Antes de produção: testes reais com WABA e número autorizados, regras de consentimento, tratamento de duplicidade de signup e revalidação de tokens.
- Implementações e migration não passaram por build/integration tests neste ambiente.

## Franquia mensal de tokens

Aplicar também `database/migrations/20261210_whatsapp_tokens.sql`. Intermediário ativo: 1.000 tokens; Premium ativo: 2.200. Essencial, teste gratuito e assinatura inativa: zero. Apenas EMPRESA/AUTONOMO autenticados acessam o módulo; pagamentos continuam independentes. O saldo é calculado no servidor a partir da assinatura vigente e do livro de consumo por titular e mês civil (America/Sao_Paulo). Não acumula entre meses; troca de plano no mesmo mês não apaga consumo. Desconectar a conta também não apaga consumo. O livro ainda não recebe lançamentos: disparos seguem desabilitados até definir o custo em tokens por categoria, faturamento Meta e implementar o worker com reserva atômica/idempotência. Não há equivalência presumida entre tokens e mensagens ou cobertura de tarifas Meta.

## Coexistência (Embedded Signup v5)
O frontend lança ES v5, com onboarding de números do WhatsApp Business app habilitado por padrão, e aceita FINISH e FINISH_WHATSAPP_BUSINESS_APP_ONBOARDING. A API recebe messaging_account_ids (ou waba_id legado), valida o número com o token autorizado, verifica is_on_biz_app/platform_type na coexistência e inscreve o aplicativo na conta de mensagens. Nenhum /register ou /deregister é executado em números do app. Não é necessário novo SQL para o vínculo. O status conectado representa vínculo autorizado salvo, não prontidão para envios. O fluxo de novos números continua sem registro final /register nesta etapa incremental.

Na Meta, confirmar que a configuração de Login para Empresas inclui WhatsApp e permite coexistência, permissões avançadas e acesso de Tech Provider. O número precisa ser elegível e estar no WhatsApp Business app (não no WhatsApp pessoal). Habilitar os campos account_update, history, smb_app_state_sync e smb_message_echoes além de messages. **Ainda não há ingestão/sincronização completa de contatos, histórico e ecos de mensagens, nem tratamento de offboarding remoto.** Meta exige sincronização em até 24 horas após onboarding; usar apenas testes controlados até completar esse pipeline e os requisitos de privacidade/consentimento. Se a janela expirar, poderá ser necessário desconectar pela opção Business Platform do app e refazer o cadastro. Não importar histórico ou enviar mensagens automaticamente nesta etapa.

Referências: https://developers.facebook.com/documentation/business-messaging/whatsapp/embedded-signup/version-5/ e https://developers.facebook.com/documentation/business-messaging/whatsapp/embedded-signup/onboarding-business-app-users/.


## Modo de teste isolado (numero proprio)
As variaveis abaixo sao configuradas no Render; nenhuma credencial deve ir para GitHub:
- WhatsApp__TestMode__Enabled=true (desativado por padrao)
- WhatsApp__TestMode__PhoneNumberId: ID do numero de producao proprio
- WhatsApp__TestMode__WabaId: ID da conta que contem o numero
- WhatsApp__TestMode__AccessToken: token novo com acesso a conta e envio
- WhatsApp__TestMode__AllowedUserId: ID numerico do usuario autenticado autorizado (EMPRESA/AUTONOMO)
- WhatsApp__TestMode__Recipient: unico destinatario de teste, em formato internacional somente digitos

Tambem exige WhatsApp__Enabled=true. Sem usuario autorizado o endpoint retorna 404 (para usuarios autenticados com papel permitido); sem configuracao valida, o envio retorna 503.
- GET /api/WhatsappBusiness/test-mode/status
- POST /api/WhatsappBusiness/test-mode/enviar, JSON {"text":"Teste NexoElo"}

O destinatario deve iniciar a conversa pelo WhatsApp antes do teste de texto (janela de atendimento de 24h). Antes de cada envio, o backend verifica se o numero pertence a WABA acessivel pelo token. HTTP 200 com aceito=true significa aceitacao, nao entrega; correlacionar mensagemId com o webhook. Nao ha disparo automatico, integracao de franquia, armazenamento do token de teste na tabela de prestadores nem suporte a templates neste modo. Usar apenas destinatario proprio/consentido. Assinatura da WABA ao app e campo messages devem estar configurados para receber eventos. Desativar o modo apos os testes.

## Politica de tokens por categoria
Intermediario: 1000 tokens, marketing proibido. Premium: 2200 tokens, teto de marketing de 20% (440 tokens), incluido no saldo total. Utilidade custa 1 token e marketing 10. O teto permite ate 44 mensagens promocionais se houver saldo total suficiente. Aplicar `database/migrations/20261215_whatsapp_token_categoria.sql` apos a migration de consumo. A leitura de saldo suporta a tabela anterior durante a transicao; registros legados sem categoria sao tratados como utilidade. A API bloqueia a preferencia promocional fora do Premium. Antes de ativar envios comerciais, o worker deve reservar atomicamente os tokens por categoria usando a regra de dominio, validar a categoria aprovada pela Meta, impedir duplicidade, verificar consentimento e reconciliar falhas. O modo de teste isolado nao consome franquia. Nenhum envio comercial foi habilitado por esta alteracao.

## Catálogo padronizado para App Review
O controlador WhatsAppTestTemplatesController permite ao titular autorizado pelo TestMode consultar e solicitar a criação dos cinco modelos fixos pt_BR na WABA de teste. GET /api/WhatsappBusiness/test-mode/modelos consulta a Meta; POST /api/WhatsappBusiness/test-mode/modelos/{chave} cria um modelo ausente, sem enviar mensagens. Chaves: confirmacao, lembrete, cancelamento, reagendamento, recuperacao. Exige whatsapp_business_management. Os modelos usam exemplos posicionais fictícios e nomes versionados. Antes da criação, verifica existência pelo nome e idioma. O status aprovado só é indicado como compatível quando a categoria e o corpo remoto correspondem ao catálogo. Consultar novamente após falha ou timeout, sem reenvio automático. A aprovação da WABA de teste não implica aprovação nas WABAs dos prestadores. O catálogo é uma etapa administrativa; não ativa campanhas, envio de templates, preenchimento de dados de clientes, reserva de tokens, opt-out automático ou seleção de destinatários. A recuperação de clientes deve exigir Premium, consentimento, supressão de descadastrados e reserva atômica do limite de marketing antes de qualquer disparo. O texto de saída exige implementação do processamento de SAIR antes da ativação comercial.

## Prévia de automações e reserva de franquia
GET /api/WhatsappBusiness/automacoes/previa?dias=90: consulta autenticada do titular, sem disparos ou débito. O proprietário do serviço delimita os agendamentos; o horário é local de São Paulo. São retornados lembretes potenciais nas próximas 24h e até cinco exemplos reais; marketing somente no Premium, com última visita concluída anterior ou igual ao corte e sem agendamento futuro. A contagem não comprova consentimento. O seletor de dias é apenas simulação, não preferência persistida. Telefones não são retornados. WhatsAppTokenReservation é uma base interna ainda não registrada no DI nem chamada por worker: serializa reservas por titular com advisory lock, consulta plano, verifica conexão e saldo e evita duplicidade do identificador entre meses. Requer migration de categoria. Manter WhatsApp:CommercialSendingEnabled ausente ou false. Antes de ativar: fila durável, integração transacional dos eventos, consentimento e opt-out, revalidação de destinatário e template, preferências por evento, limite monetário, conciliação de falhas e reserva, teste concorrente no PostgreSQL e faturamento. Não habilitar envios comerciais com esta versão.

## Fila persistente e consentimento (preparação sem envio)
Aplicar database/migrations/20261215_whatsapp_fila_consentimento.sql depois das migrations de conexão, consumo e categoria. GET /api/WhatsappBusiness/fila retorna contagens por evento/estado do titular. POST /api/WhatsappBusiness/fila/preparar-lembretes prepara lembretes com conexão, preferência, consentimento e telefone válido. POST /api/WhatsappBusiness/fila/preparar-recuperacao?inicioPeriodo=...&fimPeriodo=... usa a consulta compartilhada de recorrência, exige Premium e consentimento de marketing, exclui retornos atuais/futuros. Identificadores únicos por titular evitam duplicidade de preparação. PUT /api/WhatsappBusiness/consentimento/{prestadorId}/{categoria} (papel CLIENTE, corpo {"autorizado":true/false}) exige vínculo por agendamento, registra a decisão do próprio cliente e cancela mensagens preparadas quando revogado. Não é uma autorização presumida. Ainda não há interface para consentimento, integração com SAIR no webhook, worker, reserva vinculada à fila ou transições de envio. Não ativar CommercialSendingEnabled. Os endpoints de preparação são manuais para homologação; não enviam mensagens nem descontam tokens. Testar migrations, concorrência, datas e permissões antes de conectar o worker. A classificação histórica preserva a semântica existente das métricas; revisar a consistência UTC/local antes de produção comercial.

## Worker de preparação
WhatsAppAutomationWorker registrado como hosted service. Executa a cada cinco minutos somente com WhatsApp__Enabled=true e WhatsApp__AutomationPreparationEnabled=true. Deixar a segunda variável ausente/false até aplicar migrations e validar em homologação. Não chama a Meta, não reserva tokens e não ativa campanhas de recuperação periódicas. Usa bloqueio consultivo entre instâncias, verifica plano antes de preparar lembretes e cancela lembretes preparados que perderam elegibilidade por horário, alteração, conexão, preferência ou consentimento. O endpoint manual reutiliza a mesma preparação. Datas legadas são comparadas em UTC; prévias são exibidas em America/Sao_Paulo. Ainda é necessário revalidar plano, consentimento, categoria, saldo e destinatário no momento de envio. Não ativar CommercialSendingEnabled.
