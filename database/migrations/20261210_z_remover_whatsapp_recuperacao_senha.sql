-- Limpeza apenas da recuperacao institucional por telefone.
-- Executar depois de publicar o backend exclusivo por e-mail.
-- Nao afeta whatsapp_consumo_tokens, conexoes, preferencias ou webhooks comerciais.
BEGIN;
DROP TRIGGER IF EXISTS trg_revogar_recuperacao_whatsapp_telefone ON public.usuarios;
DROP FUNCTION IF EXISTS public.revogar_recuperacao_whatsapp_telefone();
DROP TABLE IF EXISTS public.whatsapp_recuperacao_envios;
DROP TABLE IF EXISTS public.whatsapp_recuperacao_telefone;
COMMIT;
