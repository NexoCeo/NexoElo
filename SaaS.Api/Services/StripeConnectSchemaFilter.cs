using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Npgsql;
namespace SaaS.Api.Services;

public sealed class StripeConnectSchemaException : Exception {}
public sealed class StripeConnectVinculoException : Exception {}
public sealed class StripeConnectSchemaFilter(ILogger<StripeConnectSchemaFilter> logger):IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if(context.Exception is StripeConnectSchemaException ||
           context.Exception is PostgresException {SqlState:"42P01" or "42703"})
        {
            logger.LogError("Schema de pagamentos Stripe incompleto; aplique a migration 20261211_stripe_connect_retorno.sql e a migration de documento fiscal. Trace {Trace}",context.HttpContext.TraceIdentifier);
            context.Result=new ObjectResult(new {erro="A configuração de pagamentos ainda está sendo atualizada. A migração do banco de dados Stripe Connect precisa ser aplicada.",codigo="STRIPE_SCHEMA_PENDENTE"})
            {StatusCode=503};
            context.ExceptionHandled=true;
        }
    }
}
