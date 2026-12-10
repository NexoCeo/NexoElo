-- Franquia mensal WhatsApp. Não altera assinaturas nem pagamentos.
-- Aplicar após docs/migrations/20261019_whatsapp.sql.
BEGIN;
CREATE TABLE IF NOT EXISTS public.whatsapp_consumo_tokens (
    usuario_id integer NOT NULL REFERENCES public.usuarios(id_usuario) ON DELETE CASCADE,
    competencia date NOT NULL CHECK(EXTRACT(DAY FROM competencia)=1),
    identificador text NOT NULL CHECK(length(identificador) BETWEEN 1 AND 200),
    tokens integer NOT NULL CHECK(tokens>0),
    criado_em timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY(usuario_id,competencia,identificador)
);
COMMIT;
