BEGIN;
CREATE OR REPLACE FUNCTION public.whatsapp_prepare_booking_event() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE event_name text;
BEGIN
 IF TG_OP='INSERT' THEN
   IF NEW.status_agendamento IN ('AGENDADO','CONFIRMADO') THEN event_name:='CONFIRMACAO'; END IF;
 ELSE
   IF NEW.status_agendamento='CANCELADO' AND OLD.status_agendamento IS DISTINCT FROM NEW.status_agendamento THEN event_name:='CANCELAMENTO';
   ELSIF NEW.status_agendamento IN ('AGENDADO','CONFIRMADO') AND OLD.data_agendamento IS DISTINCT FROM NEW.data_agendamento THEN event_name:='REAGENDAMENTO';
   ELSIF NEW.status_agendamento IN ('AGENDADO','CONFIRMADO') AND OLD.status_agendamento NOT IN ('AGENDADO','CONFIRMADO') THEN event_name:='CONFIRMACAO';
   END IF;
 END IF;
 IF event_name IS NOT NULL THEN
 INSERT INTO public.whatsapp_fila(usuario_id,cliente_usuario_id,agendamento_id,evento,identificador,tokens)
 SELECT s.usuario_fk,c.usuario_fk,NEW.id_agendamento,event_name,
 lower(event_name)||':'||NEW.id_agendamento||':'||to_char(NEW.data_agendamento,'YYYYMMDDHH24MISS'),1
 FROM public.servicos s JOIN public.whatsapp_conexoes w ON w.usuario_id=s.usuario_fk AND w.status='CONECTADO' AND w.confirmacoes
 JOIN public.clientes c ON c.id_cliente=NEW.cliente_fk
 JOIN public.whatsapp_consentimentos k ON k.usuario_id=s.usuario_fk AND k.cliente_usuario_id=c.usuario_fk AND k.categoria='UTILIDADE' AND k.autorizado
 WHERE s.id_servico=NEW.servico_fk
 ON CONFLICT(usuario_id,identificador) DO NOTHING;
 END IF;
 RETURN NEW;
END; $$;
DROP TRIGGER IF EXISTS whatsapp_booking_event ON public.agendamentos;
CREATE TRIGGER whatsapp_booking_event AFTER INSERT OR UPDATE OF status_agendamento,data_agendamento ON public.agendamentos
 FOR EACH ROW EXECUTE FUNCTION public.whatsapp_prepare_booking_event();
COMMIT;
