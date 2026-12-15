BEGIN;
ALTER TABLE public.whatsapp_consumo_tokens ADD COLUMN IF NOT EXISTS categoria text NOT NULL DEFAULT 'UTILIDADE';
DO $$ BEGIN
IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='whatsapp_consumo_tokens_categoria_check' AND conrelid='public.whatsapp_consumo_tokens'::regclass) THEN
ALTER TABLE public.whatsapp_consumo_tokens ADD CONSTRAINT whatsapp_consumo_tokens_categoria_check CHECK (categoria IN ('UTILIDADE','MARKETING'));
END IF;
END $$;
COMMIT;
