using System.Text.RegularExpressions;
namespace SaaS.Api.Services;

public static class StripeConnectPrefill
{
    public static Dictionary<string,object> Criar(string? nome,string? email,string? telefone,string? documento,string? fantasia,string? papel,string? tipo)
    {
        var doc=Regex.Replace(documento??"","[^0-9A-Za-z]","").ToUpperInvariant();
        var cpf=Regex.IsMatch(doc,@"^[0-9]{11}$");
        var cnpj=Regex.IsMatch(doc,@"^[A-Z0-9]{12}[0-9]{2}$");
        var pj=cnpj || (!cpf && (tipo=="PJ" || (tipo!="PF"&&papel=="EMPRESA")));
        if((cpf&&tipo=="PJ")||(cnpj&&tipo=="PF"))throw new ArgumentException("O tipo de pessoa deve corresponder ao CPF/CNPJ cadastrado no perfil.");
        var identity=new Dictionary<string,object>{{"country","br"},{"entity_type",pj?"company":"individual"}};
        var payload=new Dictionary<string,object>{{"identity",identity}};
        if(!string.IsNullOrWhiteSpace(email)&&System.Net.Mail.MailAddress.TryCreate(email,out _))payload["contact_email"]=email;
        var tel=Regex.Replace(telefone??"","[^0-9]","");
        if(tel.Length is 10 or 11)tel="55"+tel;
        if(tel.StartsWith("55")&&tel.Length is 12 or 13)payload["contact_phone"]="+"+tel;
        var display=string.IsNullOrWhiteSpace(fantasia)?nome:fantasia;
        if(!string.IsNullOrWhiteSpace(display))payload["display_name"]=display;
        if(pj){
            var business=new Dictionary<string,object>();
            // Nome de autônomo pode ser fantasia; não presumir razão social.
            if(papel=="EMPRESA"&&!string.IsNullOrWhiteSpace(nome))business["registered_name"]=nome;
            if(cnpj&&Regex.IsMatch(doc,@"^[0-9]{14}$"))business["id_numbers"]=new[]{new {type="br_cnpj",value=doc}};
            if(business.Count>0)identity["business_details"]=business;
        }else{
            var individual=new Dictionary<string,object>();
            if(cpf)individual["id_numbers"]=new[]{new {type="br_cpf",value=doc}};
            // O nome de perfil do autônomo pode ser nome fantasia. Deixar a Stripe
            // coletar o nome civil, sem inferir a partir de uma marca.
            if(individual.Count>0)identity["individual"]=individual;
        }
        return payload;
    }
}
