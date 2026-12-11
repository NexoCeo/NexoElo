-- A razão social já pertence a usuarios.nome_usuario.
-- A migração anterior de coluna separada foi descontinuada.
-- Se aplicada, preservar valores existentes antes de remover a coluna.
BEGIN;
DO $$
BEGIN
  IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='empresas' AND column_name='razao_social') THEN
    IF EXISTS (SELECT 1 FROM public.empresas WHERE length(btrim(razao_social)) > 100) THEN
      RAISE EXCEPTION 'Há razão social com mais de 100 caracteres. Revise antes de migrar.';
    END IF;
    UPDATE public.usuarios U SET nome_usuario=btrim(E.razao_social)
    FROM public.empresas E WHERE E.usuario_fk=U.id_usuario AND U.tipo_usuario='EMPRESA'
      AND NULLIF(btrim(E.razao_social),'') IS NOT NULL;
    ALTER TABLE public.empresas DROP COLUMN razao_social;
  END IF;
END $$;
COMMIT;
