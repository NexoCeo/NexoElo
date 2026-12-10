# Assinaturas — configuração de produção

## Planos do NexoElo

| Plano | Preço mensal | Serviços | Profissionais | Relatórios |
| --- | ---: | ---: | ---: | --- |
| Grátis (30 dias) | R$ 0 | Ilimitados | Ilimitados | Sim |
| Essencial | R$ 59,90 | 4 | 2 | Não |
| Intermediário | R$ 149,90 | 8 | 4 | Sim |
| Premium | R$ 249,90 | Ilimitados | Ilimitados | Sim |

O período gratuito é calculado a partir de `USUARIOS.DATA_CRIACAO_USUARIO`, sem solicitar cartão. Somente EMPRESA e AUTONOMO precisam de assinatura individual.

## Configuração no Render

Crie, **no Stripe**, três produtos com preços recorrentes mensais em BRL exatamente nos valores acima. Preencha as variáveis de ambiente abaixo com os IDs `price_...` retornados pelo Stripe:

- `Stripe__Prices__ESSENCIAL`
- `Stripe__Prices__INTERMEDIARIO`
- `Stripe__Prices__PREMIUM`
- `Stripe__SecretKey`
- `Stripe__WebhookSecret`
- `Stripe__SuccessUrl`
- `Stripe__CancelUrl`
- `Stripe__PortalReturnUrl`

Configure o endpoint de webhook em `https://nexoelo.onrender.com/api/Assinatura/webhook` e habilite os eventos `checkout.session.completed`, `customer.subscription.created`, `customer.subscription.updated` e `customer.subscription.deleted`. Nunca envie a chave secreta Stripe para o frontend.

O portal Stripe precisa permitir atualizações de assinatura, caso deseje que o cliente troque planos por ele. A atualização do plano somente é reconhecida após o webhook assinado.

## Diagnóstico de checkout

- O erro `Preco Stripe do plano nao configurado` indica variável ausente no servidor. O log passa a informar o nome exato da variável, sem registrar seu valor.
- O checkout e as trocas validam o preço na Stripe: ativo, em BRL, recorrente a cada mês e igual ao valor comercial acima. Um ID de produto, preço duplicado entre planos ou valor diferente é rejeitado antes da cobrança.
- Não utilize um preço antigo para novos checkouts como fallback. Mantenha o preço histórico apenas nas chaves legadas.
- Configure também URLs válidas de produção (não localhost), por exemplo `Stripe__SuccessUrl=https://nexoelo.nexoceo.com.br/planos?assinatura=sucesso`, `Stripe__CancelUrl=https://nexoelo.nexoceo.com.br/planos?assinatura=cancelada`, `Stripe__PortalReturnUrl=https://nexoelo.nexoceo.com.br/planos`. A rota pública /planos existe no frontend. O retorno não comprova pagamento; o webhook confirma o estado.

## Observações operacionais

- `GET /api/Assinatura/minha` retorna o plano e os limites calculados pela API autenticada.
- `POST /api/Assinatura/checkout` recebe `{ "UsuarioId": 1, "Plano": "ESSENCIAL" }` (ou INTERMEDIARIO/PREMIUM). O valor enviado pelo cliente não determina o preço; a API usa os IDs configurados no servidor.
- O bloqueio de alterações operacionais é aplicado no backend, além do bloqueio visual no React.
- O registro de serviços e a aprovação de profissionais são restringidos pelos limites do plano.
- Os registros existentes **não são excluídos** ao reduzir o plano. A seleção explícita de recursos ativos e a suspensão dos excedentes continuam pendentes, exigindo tratamento conjunto de persistência e disponibilidade pública.
- Ao cancelar, o plano mantém acesso até a data de término informada pela Stripe quando aplicável.
- **Não liberar uma cobrança real sem executar testes integrados de checkout/webhook, upgrade/downgrade e concorrência**.

## Compatibilidade

Antes do deploy, aplique `database/migrations/20261209_nomenclatura_assinaturas.sql` no Neon. Ela adiciona `ASSINATURAS.PLANO_ASSINATURA` (ESSENCIAL, INTERMEDIARIO ou PREMIUM); os webhooks e a alteração de plano persistem o nome a partir do ID de preço real, sem confiar no navegador. A autorização continua resolvendo o plano pelo Stripe Price ID e status; a coluna é descritiva, não concede acesso. GRATIS e SEM_PLANO são estados calculados e não são planos pagos persistidos.

Para preservar assinantes existentes, antes de substituir os preços atuais, copie os IDs antigos para `Stripe__LegacyPrices__ESSENCIAL`, `Stripe__LegacyPrices__INTERMEDIARIO` e `Stripe__LegacyPrices__PREMIUM` conforme necessário. As chaves antigas `Stripe__Prices__BASICO` e `Stripe__Prices__AVANCADO` também são reconhecidas apenas para leitura. A chave `Stripe__Prices__INTERMEDIARIO` mantém o nome e deve receber o novo ID de R$ 149,90; se o preço anterior ainda tiver assinantes, preserve-o em `Stripe__LegacyPrices__INTERMEDIARIO`. Novos checkouts e trocas exigem as chaves atuais. Não altere os IDs de preços já vinculados a assinaturas no banco. Se houver múltiplos preços históricos por plano, amplie o mapeamento antes de implantar. IDs não reconhecidos não liberam acesso. Preços antigos não são alterados automaticamente na Stripe.

Para preencher a coluna de assinaturas existentes, execute o bloco de backfill comentado na migração, substituindo os IDs pelos valores reais do Render (inclua os preços legados existentes). Sem essa etapa, registros anteriores permanecem nulos até nova sincronização. Faça backup e valide os registros antes do deploy. Implante frontend e backend em conjunto, evitando disponibilizar checkout durante a transição. Atualize também os preços autorizados do Customer Portal, caso esteja habilitado.

## Downgrade: selecao nao destrutiva de recursos

**Migration obrigatoria antes do primeiro downgrade:**
`database/migrations/20261015_selecao_recursos_downgrade.sql`.
A migration cria `ASSINATURA_RECURSOS_ATIVOS` no PostgreSQL. Ela nao e aplicada automaticamente pelo deploy; executar com o cliente SQL conectado ao banco correto. A API bloqueia a troca de plano enquanto a tabela nao existir.

- A pagina Minha assinatura lista recursos e solicita a escolha quando servicos ou profissionais ultrapassarem os limites do plano de destino.
- `GET /api/Assinatura/recursos` lista todos os recursos de propriedade da conta com estado `Ativo`.
- `POST /api/Assinatura/alterar-plano` recebe `ServicosAtivos` e `ProfissionaisAtivos` com os IDs dos recursos escolhidos (exatamente o limite quando ha excedente).
- `PUT /api/Assinatura/recursos` permite refazer a selecao dentro do plano vigente sem modificar preco.
- As selecoes persistidas filtram a listagem publica de servicos, os servicos por profissional, a disponibilidade e a criacao de novos agendamentos.
- Agendamentos historicos continuam no banco. Recursos excedentes nao sao excluidos.
- Atualizacao do Stripe e gravacao no PostgreSQL nao formam transacao distribuida. Em caso de falha entre as etapas, o endpoint de regularizacao permite reconstruir a selecao. Nao excluir registros manualmente.
- Para planos sem excedentes, a selecao restritiva anterior e removida.

**Recomendado antes de producao:** testar simultaneidade de alteracao de plano, associacao de profissionais e criacao de agendamentos; reforcar serializacao no banco e reconciliacao Stripe/PostgreSQL para eventos concorrentes.

## Protecao contra assinaturas duplicadas

Antes de usar o novo checkout e os webhooks, aplicar no PostgreSQL: `database/migrations/20261015_integridade_cobranca.sql`. O Render nao aplica essa migration automaticamente.

O checkout exige uma reserva por usuario (35 minutos), expira a sessao Stripe em 30 minutos e consulta assinaturas existentes no mesmo cliente Stripe. O backend grava IDs de eventos processados e protege a assinatura local contra substituicao por outra assinatura Stripe ativa.

Mudancas de plano com cancelamento programado so reativam a cobranca mediante confirmacao explicita. Nenhuma assinatura duplicada existente e cancelada automaticamente: conferir as contas na Stripe antes de reconciliar.

Recomenda-se testar concorrencia, renovacao, retransmissao e cancelamento antes de cobrar em producao.
