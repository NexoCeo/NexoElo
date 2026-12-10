BEGIN;
CREATE TABLE IF NOT EXISTS public.whatsapp_recuperacao_telefone (
    usuario_id integer PRIMARY KEY REFERENCES public.usuarios(id_usuario) ON DELETE CASCADE,
    telefone text NOT NULL CHECK (telefone ~ '^55[1-9][1-9]9[0-9]{8}$'),
    telefone_cadastro text NOT NULL,
    codigo_hash text,
    expira_em timestamptz NOT NULL,
    tentativas integer NOT NULL DEFAULT 0,
    confirmado_em timestamptz
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_whatsapp_recuperacao_telefone_confirmado
    ON public.whatsapp_recuperacao_telefone(telefone) WHERE confirmado_em IS NOT NULL;
CREATE TABLE IF NOT EXISTS public.whatsapp_recuperacao_envios (
    usuario_id integer NOT NULL REFERENCES public.usuarios(id_usuario) ON DELETE CASCADE,
    finalidade text NOT NULL CHECK(finalidade IN ('RECUPERACAO','CONFIRMACAO')),
    janela_inicio timestamptz NOT NULL,
    quantidade integer NOT NULL CHECK(quantidade>0),
    ultimo_envio timestamptz NOT NULL,
    PRIMARY KEY(usuario_id,finalidade)
);
-- Uma mudanca de telefone revoga a prova anterior e quaisquer codigos de reset pendentes.
CREATE OR REPLACE FUNCTION public.revogar_recuperacao_whatsapp_telefone() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    IF OLD.telefone_usuario IS DISTINCT FROM NEW.telefone_usuario THEN
        DELETE FROM public.whatsapp_recuperacao_telefone WHERE usuario_id=NEW.id_usuario;
        UPDATE public.recuperacao_senha SET usado=TRUE WHERE usuario_fk=NEW.id_usuario AND usado=FALSE;
    END IF;
    RETURN NEW;
END;
$$;
DROP TRIGGER IF EXISTS trg_revogar_recuperacao_whatsapp_telefone ON public.usuarios;
CREATE TRIGGER trg_revogar_recuperacao_whatsapp_telefone AFTER UPDATE OF telefone_usuario ON public.usuarios
FOR EACH ROW EXECUTE FUNCTION public.revogar_recuperacao_whatsapp_telefone();
COMMIT;
