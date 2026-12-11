using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using SaaS.Api.Security;

namespace SaaS.Api.Services;

// Applies only to provider payment management; public booking, existing payment
// consultation and webhook reconciliation retain their independent authorization.
public sealed class PagamentosPlanoFilter(PlanoAcessoService planos) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!context.HttpContext.User.TryGetUsuarioId(out var usuarioId))
        {
            context.Result = new UnauthorizedResult();
            return;
        }
        var acesso = await planos.ConsultarAsync(usuarioId);
        if (!acesso.PagamentosLiberados)
        {
            context.Result = new ObjectResult(new { erro = "A configuração de pagamentos exige um plano contratado.", codigo = "PAGAMENTOS_PLANO" })
            { StatusCode = 403 };
            return;
        }
        await next();
    }
}
