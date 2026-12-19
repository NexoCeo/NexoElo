namespace SaaS.Api.Services;

public static class WhatsAppTemplateCatalog
{
    public sealed record Model(string Key,string Name,string Title,string Category,string Body,string[] Examples);
    private static readonly Model[] Models={
        new("confirmacao","nexoelo_confirmacao_v1","Confirmação de agendamento","UTILITY","Olá, {{1}}! Confirmamos que sua solicitação de agendamento foi registrada com sucesso.\n\nServiço agendado: {{2}}\nEstabelecimento: {{3}}\nData do atendimento: {{4}}\nHorário do atendimento: {{5}}\n\nSeu agendamento está confirmado. Agradecemos pela preferência.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("lembrete","nexoelo_lembrete_v1","Lembrete de atendimento","UTILITY","Olá, {{1}}. Lembramos do seu agendamento de {{2}} em {{3}}, no dia {{4}} às {{5}}. Até breve.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("cancelamento","nexoelo_cancelamento_v1","Cancelamento de agendamento","UTILITY","Olá, {{1}}. Seu agendamento de {{2}} em {{3}}, previsto para {{4}} às {{5}}, foi cancelado. Esta é uma atualização do seu agendamento.",new[]{"Pedro","Corte","Barbearia Exemplo","20/12/2026","14:00"}),
        new("reagendamento","nexoelo_reagendamento_v1","Reagendamento","UTILITY","Olá, {{1}}. Seu agendamento de {{2}} em {{3}} foi alterado para {{4}} às {{5}}. Este é o novo horário confirmado.",new[]{"Pedro","Corte","Barbearia Exemplo","21/12/2026","15:00"}),
        new("recuperacao","nexoelo_recuperacao_v1","Recuperação de clientes","MARKETING","Olá, {{1}}! Faz algum tempo desde sua última visita a {{2}}. Que tal voltar para um novo atendimento? Responda SAIR se não quiser receber nossas novidades.",new[]{"Pedro","Barbearia Exemplo"})
    };
    public static IReadOnlyList<Model> All => Array.AsReadOnly(Models);
    public static Model? Find(string key)=>Models.FirstOrDefault(m=>m.Key==key);
}
