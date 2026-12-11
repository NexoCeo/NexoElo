-- Aplicar antes do deploy. Não altera assinaturas, não estorna registros históricos.
BEGIN;
ALTER TABLE public.pagamentos_agendamento_asaas
  ADD COLUMN IF NOT EXISTS stripe_cancelamento_solicitado_em timestamptz,
  ADD COLUMN IF NOT EXISTS stripe_refund_tentativa_em timestamptz,
  ADD COLUMN IF NOT EXISTS stripe_refund_id varchar(255);
ALTER TABLE public.pagamentos_agendamento_asaas DROP CONSTRAINT IF EXISTS pagamentos_agendamento_asaas_status_check;
ALTER TABLE public.pagamentos_agendamento_asaas ADD CONSTRAINT pagamentos_agendamento_asaas_status_check
  CHECK(status IN ('PENDENTE','PAGO','FALHOU','REEMBOLSADO','CANCELADO','ESTORNO_PENDENTE','ESTORNO_FALHOU'));
CREATE INDEX IF NOT EXISTS ix_stripe_estornos_pendentes ON public.pagamentos_agendamento_asaas(atualizado_em,agendamento_fk)
  WHERE provedor='STRIPE' AND status='ESTORNO_PENDENTE';
COMMIT;
