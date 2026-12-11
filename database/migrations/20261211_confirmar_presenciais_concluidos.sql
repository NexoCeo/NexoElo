-- Confirma recebimentos presenciais de atendimentos já concluídos.
-- Não cria cobranças, não altera pagamentos online, reembolsos ou assinaturas.
BEGIN;
UPDATE public.pagamentos_agendamento_asaas P
SET status='PAGO', atualizado_em=NOW()
FROM public.agendamentos A JOIN public.servicos S ON S.id_servico=A.servico_fk
WHERE P.agendamento_fk=A.id_agendamento AND P.recebedor_usuario_fk=S.usuario_fk
  AND UPPER(A.status_agendamento)='CONCLUIDO'
  AND P.metodo='PRESENCIAL' AND P.status='PENDENTE';
COMMIT;
