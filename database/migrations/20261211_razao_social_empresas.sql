-- Razão social é independente do nome de exibição. Não inferir dados legais de nomes comerciais.
BEGIN;
ALTER TABLE public.empresas ADD COLUMN IF NOT EXISTS razao_social varchar(255);
COMMIT;
