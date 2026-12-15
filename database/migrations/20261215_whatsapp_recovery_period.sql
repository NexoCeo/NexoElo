BEGIN;
ALTER TABLE public.whatsapp_conexoes ADD COLUMN IF NOT EXISTS meses_recuperacao integer NOT NULL DEFAULT 3 CHECK(meses_recuperacao IN (3,6,12,24));
COMMIT;
