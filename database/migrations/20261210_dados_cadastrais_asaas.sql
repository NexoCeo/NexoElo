-- Cadastro financeiro privado do titular, separado das assinaturas.
-- Executar após 20261210_pagamentos_asaas.sql. Não altera tabelas Stripe.
BEGIN;
CREATE TABLE IF NOT EXISTS public.dados_cadastrais_asaas (
    usuario_fk INTEGER NOT NULL REFERENCES public.usuarios(id_usuario) ON DELETE CASCADE,
    ambiente VARCHAR(12) NOT NULL CHECK(ambiente IN ('sandbox','producao')),
    dados_cipher TEXT NOT NULL,
    atualizado_em TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY(usuario_fk,ambiente)
);
COMMIT;
