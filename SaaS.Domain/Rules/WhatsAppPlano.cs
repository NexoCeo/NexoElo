namespace SaaS.Domain.Rules;

public static class WhatsAppPlano
{
    public static int LimiteMensal(string? plano,bool acessoAtivo)=>acessoAtivo?PlanoAssinaturaCatalogo.Normalizar(plano) switch
    {
        "INTERMEDIARIO"=>1000,
        "PREMIUM"=>2200,
        _=>0
    }:0;

    // A competência usa o calendário brasileiro, não a data UTC do servidor.
    public static DateOnly Competencia(DateTimeOffset instante)
    {
        var local=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instante,"America/Sao_Paulo");
        return new DateOnly(local.Year,local.Month,1);
    }
}
