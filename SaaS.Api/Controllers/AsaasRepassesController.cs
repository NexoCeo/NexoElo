using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.Api.Security;
using SaaS.Api.Services;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/pagamentos-agendamento/repasses")]
[Authorize(Roles="EMPRESA,AUTONOMO")]
public sealed class AsaasRepassesController(AsaasRepasses repasses):ControllerBase
{
    public sealed record ConfigurarRequest(bool Ativo,bool Autorizou);
    [HttpGet]
    [ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
    public async Task<IActionResult> Consultar()
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        return Ok(await repasses.Consultar(id));
    }
    [HttpPut]
    public async Task<IActionResult> Configurar([FromBody] ConfigurarRequest request)
    {
        if(!User.TryGetUsuarioId(out var id))return Unauthorized();
        try { await repasses.Configurar(id,request.Ativo,request.Autorizou);return Ok(await repasses.Consultar(id)); }
        catch(ArgumentException ex){return BadRequest(new {erro=ex.Message});}
        catch(AsaasFalha ex){return StatusCode(422,new {erro=ex.Detalhe});}
    }
}
