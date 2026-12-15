namespace SaaS.Domain.Rules;

public static class WhatsAppPlano
{
    public static int LimiteMensal(string? plano,bool acessoAtivo)=>acessoAtivo?PlanoAssinaturaCatalogo.Normalizar(plano) switch
    {
        "INTERMEDIARIO"=>1000,
        "PREMIUM"=>2200,
        _=>0
    }:0;

    // Tokens internos: marketing custa dez vezes a unidade de utilidade.
    public const int CustoUtilidade = 1;
    public const int CustoMarketing = 10;
    public const int PercentualMarketingPremium = 20;
    public static int LimiteMarketing(string? plano,bool ativo)=>
        ativo && PlanoAssinaturaCatalogo.Normalizar(plano)=="PREMIUM"
        ? LimiteMensal(plano,ativo)*PercentualMarketingPremium/100 : 0;

    // O teto promocional faz parte da franquia total, nao e um saldo adicional.
    public static bool PodeConsumir(int limite,int limiteMarketing,long usados,long marketingUsados,bool marketing)
    {
        if(usados<0 || marketingUsados<0 || marketingUsados>usados || limite<0 || limiteMarketing<0 || limiteMarketing>limite || usados>limite)return false;
        var custo=marketing?CustoMarketing:CustoUtilidade;
        return limite-usados>=custo && (!marketing || (marketingUsados<=limiteMarketing && limiteMarketing-marketingUsados>=custo));
    }

    // A competência usa o calendário brasileiro, não a data UTC do servidor.
    public static DateOnly Competencia(DateTimeOffset instante)
    {
        var local=TimeZoneInfo.ConvertTimeBySystemTimeZoneId(instante,"America/Sao_Paulo");
        return new DateOnly(local.Year,local.Month,1);
    }
}
