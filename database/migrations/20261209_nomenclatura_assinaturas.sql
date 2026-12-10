-- Aplicar no Neon antes de implantar o backend.
-- Não altera valores, Stripe Price IDs, subscriptions ou status existentes.
BEGIN;
ALTER TABLE public.assinaturas
    ADD COLUMN IF NOT EXISTS plano_assinatura VARCHAR(20);
ALTER TABLE public.assinaturas
    DROP CONSTRAINT IF EXISTS ck_assinaturas_plano_nomenclatura;
UPDATE public.assinaturas
SET plano_assinatura = CASE plano_assinatura
    WHEN 'BASICO' THEN 'ESSENCIAL'
    WHEN 'PROFISSIONAL' THEN 'INTERMEDIARIO'
    WHEN 'AVANCADO' THEN 'PREMIUM'
    ELSE plano_assinatura END
WHERE plano_assinatura IN ('BASICO','PROFISSIONAL','AVANCADO');
DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conrelid = 'public.assinaturas'::regclass
          AND conname = 'ck_assinaturas_plano_nomenclatura'
    ) THEN
        ALTER TABLE public.assinaturas ADD CONSTRAINT ck_assinaturas_plano_nomenclatura
            CHECK (plano_assinatura IN ('ESSENCIAL','INTERMEDIARIO','PREMIUM'));
    END IF;
END $$;
COMMIT;

-- Backfill opcional para registros existentes: copie os IDs reais do Render,
-- novos E antigos quando aplicável. Remova as linhas que não se aplicam.
-- Revise os IDs antes de executar; nunca altere STRIPE_PRICE_ID para renomear.
-- WITH mapeamento(price_id, plano) AS (
--     VALUES ('price_SUBSTITUIR_ESSENCIAL', 'ESSENCIAL'),
--            ('price_SUBSTITUIR_INTERMEDIARIO', 'INTERMEDIARIO'),
--            ('price_SUBSTITUIR_PREMIUM', 'PREMIUM'),
--            ('price_SUBSTITUIR_BASICO_LEGADO', 'ESSENCIAL'),
--            ('price_SUBSTITUIR_INTERMEDIARIO_LEGADO', 'INTERMEDIARIO'),
--            ('price_SUBSTITUIR_AVANCADO_LEGADO', 'PREMIUM')
-- ), validos AS (
--     SELECT price_id, min(plano) AS plano FROM mapeamento
--     WHERE price_id NOT LIKE 'price_SUBSTITUIR_%'
--     GROUP BY price_id HAVING count(DISTINCT plano) = 1
-- )
-- UPDATE public.assinaturas a SET plano_assinatura = v.plano
-- FROM validos v WHERE a.stripe_price_id = v.price_id;

-- Conferência após o backfill:
-- SELECT plano_assinatura, stripe_price_id, count(*) FROM public.assinaturas
-- GROUP BY plano_assinatura, stripe_price_id ORDER BY plano_assinatura;
