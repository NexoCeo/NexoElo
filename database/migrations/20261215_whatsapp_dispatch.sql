BEGIN;
ALTER TABLE public.whatsapp_fila ADD COLUMN IF NOT EXISTS phone_number_id text;
ALTER TABLE public.whatsapp_fila ADD COLUMN IF NOT EXISTS motivo text;
CREATE INDEX IF NOT EXISTS whatsapp_fila_dispatch_idx ON public.whatsapp_fila(estado,agendado_para,id);
CREATE INDEX IF NOT EXISTS whatsapp_eventos_wamid_idx ON public.whatsapp_eventos(phone_number_id,wamid) WHERE wamid IS NOT NULL;
COMMIT;
