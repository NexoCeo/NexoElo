-- Executar no Neon com backup e escritas de cadastro/perfil suspensas.
-- Fase 1: copiar documentos para a tabela de usuários; manter coluna anterior até deploy.
BEGIN;
ALTER TABLE public.usuarios ADD COLUMN IF NOT EXISTS cpf_cnpj varchar(14);
DO $$
BEGIN
 IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema='public' AND table_name='empresas' AND column_name='cnpj_empresa') THEN
  IF EXISTS (SELECT 1 FROM public.empresas WHERE NULLIF(btrim(cnpj_empresa),'') IS NOT NULL
    AND regexp_replace(upper(cnpj_empresa),'[. /-]','','g') !~ '^([0-9]{11}|[A-Z0-9]{12}[0-9]{2})$') THEN
   RAISE EXCEPTION 'Existem documentos legados fora do formato esperado. Revise antes de migrar.';
  END IF;
  IF EXISTS (SELECT usuario_fk FROM public.empresas WHERE NULLIF(btrim(cnpj_empresa),'') IS NOT NULL
    GROUP BY usuario_fk HAVING count(DISTINCT regexp_replace(upper(cnpj_empresa),'[. /-]','','g'))>1) THEN
   RAISE EXCEPTION 'Documentos diferentes para o mesmo usuario. Revise antes de migrar.';
  END IF;
  UPDATE public.usuarios U SET cpf_cnpj=regexp_replace(upper(E.cnpj_empresa),'[. /-]','','g')
  FROM public.empresas E WHERE U.id_usuario=E.usuario_fk AND U.cpf_cnpj IS NULL AND NULLIF(btrim(E.cnpj_empresa),'') IS NOT NULL;
 END IF;
 IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conrelid='public.usuarios'::regclass AND conname='ck_usuarios_cpf_cnpj_formato') THEN
  ALTER TABLE public.usuarios ADD CONSTRAINT ck_usuarios_cpf_cnpj_formato
  CHECK (cpf_cnpj IS NULL OR cpf_cnpj ~ '^([0-9]{11}|[A-Z0-9]{12}[0-9]{2})$');
 END IF;
END $$;
COMMIT;
