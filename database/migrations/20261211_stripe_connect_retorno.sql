-- Executar antes de habilitar Stripe Connect. Preserva todas as transações Asaas.
-- O nome físico do livro financeiro legado permanece para compatibilidade com relatórios.
BEGIN;
CREATE TABLE IF NOT EXISTS public.configuracoes_pagamento_stripe (
 usuario_fk integer PRIMARY KEY REFERENCES public.usuarios(id_usuario),
 modalidade varchar(12) NOT NULL DEFAULT 'PRESENCIAL' CHECK(modalidade IN ('PRESENCIAL','ONLINE','AMBOS')),
 stripe_connected_account_id varchar(100) UNIQUE,
 atualizado_em timestamptz NOT NULL DEFAULT now()
);
ALTER TABLE public.pagamentos_agendamento_asaas ADD COLUMN IF NOT EXISTS provedor varchar(12) NOT NULL DEFAULT 'ASAAS';
UPDATE public.pagamentos_agendamento_asaas SET provedor='PRESENCIAL' WHERE metodo='PRESENCIAL';
ALTER TABLE public.pagamentos_agendamento_asaas ADD COLUMN IF NOT EXISTS stripe_session_id varchar(255);
ALTER TABLE public.pagamentos_agendamento_asaas ADD COLUMN IF NOT EXISTS stripe_payment_intent_id varchar(255);
ALTER TABLE public.pagamentos_agendamento_asaas ADD COLUMN IF NOT EXISTS stripe_conta_id varchar(100);
ALTER TABLE public.pagamentos_agendamento_asaas ADD COLUMN IF NOT EXISTS tentativa integer NOT NULL DEFAULT 0;
CREATE UNIQUE INDEX IF NOT EXISTS ux_pag_agen_stripe_session ON public.pagamentos_agendamento_asaas(stripe_session_id) WHERE stripe_session_id IS NOT NULL;
CREATE TABLE IF NOT EXISTS public.pagamentos_stripe_webhooks(event_id varchar(255) PRIMARY KEY,processado_em timestamptz NOT NULL DEFAULT now());
COMMIT;
