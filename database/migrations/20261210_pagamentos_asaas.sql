-- Executar com backup e pagamentos de agendamentos temporariamente desativados.
-- Não altera ASSINATURAS, STRIPE_WEBHOOK_PROCESSADOS ou outras tabelas de cobrança recorrente.
BEGIN;
CREATE TABLE IF NOT EXISTS configuracoes_pagamento_asaas (
 usuario_fk INTEGER PRIMARY KEY REFERENCES usuarios(id_usuario),
 modalidade VARCHAR(12) NOT NULL DEFAULT 'PRESENCIAL' CHECK(modalidade IN ('PRESENCIAL','ONLINE','AMBOS')),
 asaas_account_id VARCHAR(100) UNIQUE, asaas_wallet_id VARCHAR(100) UNIQUE, asaas_key_cipher TEXT,
 ambiente VARCHAR(12) CHECK(ambiente IN ('sandbox','producao')),
 criando BOOLEAN NOT NULL DEFAULT false, criada_em TIMESTAMPTZ,
 atualizado_em TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE TABLE IF NOT EXISTS pagamentos_agendamento_asaas (
 id_pagamento BIGSERIAL PRIMARY KEY, agendamento_fk INTEGER NOT NULL UNIQUE REFERENCES agendamentos(id_agendamento),
 recebedor_usuario_fk INTEGER NOT NULL REFERENCES usuarios(id_usuario),
 cliente_usuario_fk INTEGER NOT NULL REFERENCES usuarios(id_usuario),
 valor_centavos BIGINT NOT NULL CHECK(valor_centavos>0),
 valor_servico_centavos BIGINT,
 metodo VARCHAR(12) NOT NULL CHECK(metodo IN ('PRESENCIAL','ONLINE')),
 status VARCHAR(20) NOT NULL CHECK(status IN ('PENDENTE','PAGO','FALHOU','REEMBOLSADO')),
 meio_online VARCHAR(16) CHECK(meio_online IN ('PIX','CREDIT_CARD')),
 asaas_conta_id VARCHAR(100), asaas_checkout_id VARCHAR(255) UNIQUE, referencia VARCHAR(100) UNIQUE,
 criado_em TIMESTAMPTZ NOT NULL DEFAULT NOW(), atualizado_em TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX IF NOT EXISTS ix_pagamentos_asaas_recebedor ON pagamentos_agendamento_asaas(recebedor_usuario_fk);
CREATE TABLE IF NOT EXISTS pagamentos_asaas_webhooks(event_id VARCHAR(255) PRIMARY KEY,processado_em TIMESTAMPTZ NOT NULL DEFAULT NOW());
DO $$
BEGIN
 IF to_regclass('public.pagamentos_agendamento') IS NOT NULL THEN
  LOCK TABLE public.pagamentos_agendamento IN ACCESS EXCLUSIVE MODE;
  IF EXISTS(SELECT 1 FROM public.pagamentos_agendamento WHERE metodo='ONLINE') THEN
   RAISE EXCEPTION 'Existem pagamentos online legados. Concilie e preserve os registros Stripe antes de remover as tabelas.';
  END IF;
  INSERT INTO pagamentos_agendamento_asaas(agendamento_fk,recebedor_usuario_fk,cliente_usuario_fk,valor_centavos,metodo,status,criado_em,atualizado_em)
  SELECT agendamento_fk,recebedor_usuario_fk,cliente_usuario_fk,valor_centavos,metodo,status,criado_em,atualizado_em
  FROM public.pagamentos_agendamento WHERE metodo='PRESENCIAL' ON CONFLICT(agendamento_fk) DO NOTHING;
 END IF;
 IF to_regclass('public.configuracoes_pagamento') IS NOT NULL THEN
  LOCK TABLE public.configuracoes_pagamento IN ACCESS EXCLUSIVE MODE;
  INSERT INTO configuracoes_pagamento_asaas(usuario_fk,modalidade)
  SELECT usuario_fk,'PRESENCIAL' FROM public.configuracoes_pagamento ON CONFLICT(usuario_fk) DO NOTHING;
 END IF;
END $$;
DROP TABLE IF EXISTS pagamentos_agendamento_webhooks;
DROP TABLE IF EXISTS pagamentos_agendamento;
DROP TABLE IF EXISTS configuracoes_pagamento;
COMMIT;
