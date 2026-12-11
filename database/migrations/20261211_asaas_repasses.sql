-- Repasses automáticos opcionais, autorizados pelo titular. Não altera Stripe.
BEGIN;
CREATE TABLE IF NOT EXISTS public.asaas_repasses_config (
 usuario_fk integer NOT NULL REFERENCES public.usuarios(id_usuario),
 ambiente varchar(12) NOT NULL CHECK(ambiente IN ('sandbox','producao')),
 conta_asaas varchar(100) NOT NULL,
 destino_cipher text NOT NULL,
 ativo boolean NOT NULL DEFAULT false,
 autorizado_em timestamptz NOT NULL DEFAULT now(),
 PRIMARY KEY(usuario_fk,ambiente)
);
CREATE TABLE IF NOT EXISTS public.asaas_repasses (
 referencia varchar(100) PRIMARY KEY,
 usuario_fk integer NOT NULL REFERENCES public.usuarios(id_usuario),
 ambiente varchar(12) NOT NULL,
 conta_asaas varchar(100) NOT NULL,
 dia date NOT NULL,
 valor_centavos bigint NOT NULL CHECK(valor_centavos>0),
 transferencia_id varchar(100),
 status varchar(20) NOT NULL CHECK(status IN ('ENVIANDO','PENDENTE','CONCLUIDO','FALHOU','INCERTO')),
 atualizado_em timestamptz NOT NULL DEFAULT now(),
 UNIQUE(usuario_fk,ambiente,dia)
);
CREATE UNIQUE INDEX IF NOT EXISTS ix_asaas_repasse_aberto ON public.asaas_repasses(usuario_fk,ambiente) WHERE status IN ('ENVIANDO','PENDENTE','INCERTO');
COMMIT;
