# WhatsApp institucional — recuperação de senha
Aplique a migração database/migrations/20261210_whatsapp_recuperacao_senha.sql após a migration de hardening de recuperação de senha. Os telefones existentes NÃO são marcados como verificados automaticamente.

No Render:
- WhatsAppInstitucional__Enabled=false até configurar e testar tudo.
- WhatsAppInstitucional__PhoneNumberId: ID do número institucional.
- WhatsAppInstitucional__WabaId: ID da WABA institucional, identificador obrigatório de configuração.
- WhatsAppInstitucional__AccessToken: token com whatsapp_business_messaging, exclusivo da conta institucional.
- WhatsAppInstitucional__TemplateRecuperacaoSenha: template AUTHENTICATION, idioma pt_BR, botão COPY_CODE, expiração 10 minutos (também usado na confirmação do telefone).
- WhatsApp__GraphVersion: versão suportada; fallback atual v23.0.

Nunca enviar tokens ao navegador. A aplicação utiliza o endpoint /{PhoneNumberId}/messages e não consome saldo dos estabelecimentos. O envio aceito pela API não prova entrega. Erros Meta registram somente HTTP/código/subcódigo e ID interno do usuário; respostas públicas de recuperação via WhatsApp são genéricas para não confirmar existência de cadastro. O frontend consulta GET /api/RecuperacaoSenha/canais. O email existente permanece compatível.

Antes de recuperar por telefone, o usuário autenticado precisa informar sua senha atual e confirmar o código recebido no número já cadastrado pelo endpoint /api/Auth/recuperacao-telefone. Alterações do número revogam a confirmação e resets pendentes. O código vale 10 minutos, há limite de cinco tentativas e envio por conta (60 segundos, até três em dez minutos por finalidade), além do rate limit por IP existente. Nenhuma assinatura é exigida. Não confundir com WhatsApp Business dos estabelecimentos.

Ativação e envio real dependem da Meta, número, token e template aprovado. Validar conexão, entrega, erros, fluxo por e-mail, limites e alteração de telefone em ambiente de teste antes de produção.
