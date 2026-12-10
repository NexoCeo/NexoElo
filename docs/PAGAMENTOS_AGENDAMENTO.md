# Pagamentos de agendamentos — Asaas

As assinaturas do NexoElo permanecem na Stripe. Este módulo usa subcontas Asaas, com cobrança diretamente na subconta do estabelecimento (sem split ou comissão NexoCeo). Pix e cartão à vista usam checkout hospedado; o NexoElo não recebe dados de cartão.

## Implantação
1. Faça backup do Neon, desative temporariamente os pagamentos de agendamentos e aplique `database/migrations/20261210_pagamentos_asaas.sql`. A migração preserva pagamentos presenciais, recria configurações em PRESENCIAL e remove as três tabelas antigas. Se houver qualquer pagamento online Stripe registrado, ela aborta inteira: concilie e arquive o histórico antes de remover. Não execute a migração antiga novamente.
2. Crie a conta-pai PJ no Asaas Sandbox e solicite a habilitação de subcontas/BaaS. Habilite a autoaprovação no Sandbox para testar. Produção requer aprovação comercial e regulatória do Asaas.
3. Render (não alterar Stripe__SecretKey nem Stripe__WebhookSecret):
   - Asaas__Ambiente=sandbox (produção: producao)
   - Asaas__ApiKey=chave da conta-pai no ambiente selecionado
   - Asaas__EncryptionKey=32 bytes aleatórios em Base64 (openssl rand -base64 32); preservar em backup seguro
   - Asaas__WebhookSecret=segredo aleatório de pelo menos 32 caracteres (openssl rand -hex 32); preservar
   - Asaas__WebhookBaseUrl=https://nexoelo.onrender.com
   - Asaas__WebhookEmail=e-mail operacional da plataforma
   - Asaas__TarifaCartaoBps=299; Asaas__TarifaCartaoFixaCentavos=49; Asaas__TarifaPixCentavos=199 (estimativas; confirmar contrato e regras de acréscimo ao consumidor).
4. Implantar backend e frontend coordenadamente após SQL. Usar banco isolado por ambiente; chaves de subconta são cifradas com AES-GCM e vinculadas ao recebedor e ambiente. Não alternar ambiente no mesmo banco.
5. Criar subconta pelo formulário do NexoElo. O webhook exclusivo de cada subconta é provisionado na criação: /api/pagamentos-agendamento/webhook-asaas/{recebedor}, token derivado do segredo e recebedor; eventos CHECKOUT_PAID, CHECKOUT_CANCELED e CHECKOUT_EXPIRED.
6. Consultar aprovação e documentos; seguir onboardingUrl quando fornecido. Documentos sem link precisam de atendimento/fluxo adicional de envio via API (não implementado neste módulo). Aprovação final general=APPROVED é obrigatória.
7. Habilitar modalidade online e testar checkout, retorno, webhook e conciliação; callback não confirma pagamento. Retirar os dois webhooks antigos de agendamentos no painel Stripe somente após conciliar histórico; preservar webhook de assinaturas.

## Segurança e limitações
- Valores calculados no servidor; token, conta, checkout e valor verificados no webhook; não expõe chaves ao frontend.
- Falha de rede durante criação de conta ou checkout pode deixar uma reserva de conciliação. Não repetir automaticamente: consultar Asaas e reconciliar manualmente para não duplicar cobrança/subconta.
- Pagamento presencial preservado. Estornos e disputas não são automatizados; conciliar pelo Asaas, não liberar cancelamento de atendimento online pago sem política de estorno. Validação de checkout e onboarding em Sandbox necessária; tarifas e habilitação dependem do contrato.
- Docs: https://docs.asaas.com/reference/criar-subconta ; https://docs.asaas.com/reference/criar-novo-checkout ; https://docs.asaas.com/docs/eventos-para-checkout .

## Dados cadastrais

Aplique também `database/migrations/20261210_dados_cadastrais_asaas.sql`. O GET autenticado `dados-cadastrais` carrega nome, e-mail, telefone e CNPJ de USUARIOS/EMPRESAS na primeira visita. O cadastro atual não guarda endereço postal, CPF de autônomo, natureza jurídica, renda ou nascimento. CEP, logradouro, número e bairro ausentes são sugeridos pela geocodificação reversa das coordenadas de LOCALIZACAO_USUARIOS, usando o serviço Nominatim existente. O usuário deve confirmar as sugestões, pois podem corresponder ao imóvel mais próximo ou estar incompletas. Dados já preenchidos não são substituídos. CPF, natureza jurídica, renda e nascimento não são inferidos. O titular pode salvar os complementos como rascunho ou ao criar a subconta; o cadastro financeiro é cifrado por recebedor e ambiente, com finalidade separada da credencial. Não sobrescreve o perfil geral; dados não são retornados a terceiros. Nome de exibição pode não ser razão social: confirme antes de enviar ao Asaas. A mesma chave de criptografia existente é necessária.

## Sincronização da situação cadastral

GET minha-configuracao consulta o status sem mutação. POST minha-configuracao, autenticado para EMPRESA/AUTONOMO, sincroniza a conta do titular e, somente com Asaas__Ambiente=sandbox explicitamente configurado e subconta do mesmo ambiente, solicita aprovação simulada se pendente; consulta novamente o status antes de liberar. A página chama POST ao abrir e ao atualizar. Nenhuma simulação em produção ou por acesso público. O diagnóstico privado mostra etapa, HTTP/código Asaas e estados cadastrais; logs não registram corpo bruto ou credenciais. A consulta não é um polling periódico. A confirmação real continua exigindo general=APPROVED.
