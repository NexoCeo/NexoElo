-- Fase 2: executar somente após confirmar o deploy do backend novo e a cópia dos documentos.
BEGIN;
ALTER TABLE public.empresas DROP COLUMN IF EXISTS cnpj_empresa;
COMMIT;
