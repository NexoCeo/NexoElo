using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SaaS.Api.Security;
using SaaS.Api.Services;

namespace SaaS.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/Auth/recuperacao-telefone")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class RecuperacaoTelefoneController(WhatsAppRecoveryService service) : ControllerBase
{
    public sealed record SenhaRequest(string Senha);
    public sealed record CodigoRequest(string Codigo);

    [HttpGet]
    public async Task<IActionResult> Status()
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        if(!service.Disponivel) return Ok(new { disponivel=false, temTelefone=false, confirmado=false });
        var (temTelefone,confirmado)=await service.StatusAsync(id);
        return Ok(new { disponivel=true, temTelefone, confirmado });
    }

    [HttpPost("enviar-codigo")]
    [EnableRateLimiting("password-recovery-email")]
    public async Task<IActionResult> Enviar(SenhaRequest request)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        var resultado=await service.IniciarConfirmacaoAsync(id,request.Senha);
        return resultado switch
        {
            "ENVIADO"=>Ok(new {message="Codigo solicitado."}),
            "LIMITE"=>StatusCode(429,new {message="Aguarde antes de solicitar outro codigo."}),
            "INDISPONIVEL" or "FALHA_ENVIO"=>StatusCode(503,new {message="Nao foi possivel enviar o codigo.",codigo=resultado}),
            _=>BadRequest(new {message="Confira sua senha atual e o celular cadastrado.",codigo=resultado})
        };
    }

    [HttpPost("confirmar")]
    [EnableRateLimiting("password-recovery")]
    public async Task<IActionResult> Confirmar(CodigoRequest request)
    {
        if(!User.TryGetUsuarioId(out var id)) return Unauthorized();
        return await service.ConfirmarAsync(id,request.Codigo??"")
            ? Ok(new {confirmado=true}) : BadRequest(new {message="Codigo invalido, expirado ou telefone indisponivel."});
    }
}
