# Pagamentos de agendamentos — Stripe Connect

Stripe Billing permanece isolada. Novos pagamentos online usam Direct Charges na conta conectada, sem application_fee para a NexoCeo. Registros e webhook Asaas são preservados; o worker Asaas de repasses foi desativado.

## Implantação
1. Backup Neon e suspensão de novas cobranças. Confirme a coluna usuarios.cpf_cnpj (migration 20261211_documento_usuarios.sql). Execute database/migrations/20261211_stripe_connect_retorno.sql antes do deploy. Não execute as migrations antigas de remoção. Concilie pagamentos/repasses Asaas e contas Stripe antigas cujo vínculo local foi removido antes de criar novas.
2. Configure Connect e Accounts v2 no Stripe Dashboard: Direct Charges, fees_collector e losses_collector stripe. Homologue PF/PJ/MEI e componentes incorporados.
3. Render: reutilize a variável existente Stripe__SecretKey para Billing e Connect. Não altere Stripe__WebhookSecret das assinaturas.
   - PagamentoAgendamento__ConnectHabilitado=false
   - Stripe__SecretKey: chave compartilhada já existente; não duplicar. A chave pública Connect deve pertencer à mesma conta e ambiente (teste ou produção).
   - PagamentoAgendamento__StripePublishableKey=pk_... (mesma conta e ambiente de Stripe__SecretKey)
   - PagamentoAgendamento__ConnectWebhookSecret=whsec_... (destino Connected accounts)
   - PagamentoAgendamento__SolicitarPix=true (solicitação inicial em novas contas; false desativa apenas a solicitação automática)
   - PagamentoAgendamento__TarifaPixBps=119
   - PagamentoAgendamento__TarifaCartaoBps=399
   - PagamentoAgendamento__TarifaCartaoFixaCentavos=39
4. Webhook Connect: https://nexoelo.onrender.com/api/pagamentos-agendamento/webhook-connect ; eventos snapshot checkout.session.completed, checkout.session.async_payment_succeeded, checkout.session.async_payment_failed, checkout.session.expired.
5. Implantar API e frontend coordenadamente após SQL. Habilitar Connect em QA com banco e chaves isolados (incluindo a chave compartilhada de Billing); validar cadastro, componentes, pagamento, webhook e repasse. Só então habilitar produção. Não trocar ambientes no mesmo banco. Sem Connect habilitado, pagamentos online indisponíveis.
6. O prestador autoriza o prefill de nome de exibição, e-mail, telefone, CPF/CNPJ numérico e razão social de Empresa. Não presume nome civil a partir de fantasia, endereço a partir de coordenadas, tipo societário ou representante. CNPJ alfanumérico deve ser coletado pela Stripe até confirmar suporte da API. Onboarding incremental: currently_due, futureRequirements omit. A Stripe pode exigir autenticação e verificação documental/facial.
7. Confirme taxas contratuais antes de habilitar pagamentos. O gross-up é estimado; não garante valor líquido idêntico em todos os cartões, promoções ou estornos. Pagamentos legados não podem ser cobrados novamente. Estornos/disputas ainda exigem conciliação. Preserve credenciais/webhook Asaas enquanto existirem pendências.

Referências: https://docs.stripe.com/api/v2/core/accounts/create ; https://docs.stripe.com/connect/supported-embedded-components/account-onboarding ; https://docs.stripe.com/connect/direct-charges .


## Recuperação de conta anterior após retorno do Asaas
O módulo detecta contas Stripe v2 merchant com metadata nexoelo_recebedor_id correspondente ao ID do titular, no mesmo modo da chave configurada. Se houver candidato, bloqueia nova criação; não vincula automaticamente apenas por metadata. O operador deve conferir no Dashboard e nos registros originais da plataforma a titularidade, ID acct_ da conta e ambiente, então restaurar o vínculo no Neon em configuracoes_pagamento_stripe (usuario_fk, stripe_connected_account_id), mantendo modalidade PRESENCIAL até aprovação. Não use o ID da conta principal Stripe. Não exclua a conta restrita; conclua os requisitos no onboarding incorporado.

Se GET minha-configuracao retornar STRIPE_SCHEMA_PENDENTE, verifique as migrations de documento fiscal e retorno Connect. O módulo não altera schema em runtime.

## Pix
Accounts v2 não suporta pix_payments atualmente. O NexoElo consulta GET /v1/accounts/{acct}/capabilities/pix_payments e solicita POST requested=true na mesma conta. A página Pagamentos permite solicitar explicitamente em contas existentes, sem recriar ou modificar o vínculo. Se a Stripe negar acesso v1 ou exigir ativação no Dashboard, habilite suporte Accounts v1 quando aplicável e confira Formas de pagamento / Editar capabilities da conta conectada. Apenas status active confirmado libera Pix no checkout; erro de consulta não bloqueia cartão. O saldo líquido é repassado à conta bancária do prestador conforme disponibilidade e agenda Stripe.
