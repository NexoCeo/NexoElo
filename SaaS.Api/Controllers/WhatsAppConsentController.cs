using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/WhatsappBusiness/consentimento")]
[Authorize(Roles="CLIENTE")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class WhatsAppConsentController : ControllerBase
{
    private readonly IConfiguration _config;
    public WhatsAppConsentController(IConfiguration config)=>_config=config;
    [HttpGet]
    public async Task<IActionResult> List()
    {
        if(!User.TryGetUsuarioId(out var cliente))return Unauthorized();
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        await using var cmd=new NpgsqlCommand(@"
 SELECT DISTINCT u.id_usuario,coalesce(nullif(e.nome_fantasia,''),u.nome_usuario),
 coalesce(k.autorizado,false),coalesce(m.autorizado,false)
 FROM agendamentos a JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN servicos s ON s.id_servico=a.servico_fk JOIN usuarios u ON u.id_usuario=s.usuario_fk
 LEFT JOIN empresas e ON e.usuario_fk=u.id_usuario
 LEFT JOIN whatsapp_consentimentos k ON k.usuario_id=u.id_usuario AND k.cliente_usuario_id=@cliente AND k.categoria='UTILIDADE'
 LEFT JOIN whatsapp_consentimentos m ON m.usuario_id=u.id_usuario AND m.cliente_usuario_id=@cliente AND m.categoria='MARKETING'
 WHERE c.usuario_fk=@cliente AND u.tipo_usuario IN ('EMPRESA','AUTONOMO') ORDER BY 2",db);
        cmd.Parameters.AddWithValue("cliente",cliente);
        var items=new List<object>();
        await using var rd=await cmd.ExecuteReaderAsync(ct);
        while(await rd.ReadAsync(ct))items.Add(new {prestadorId=rd.GetInt32(0),nome=rd.GetString(1),utilidade=rd.GetBoolean(2),marketing=rd.GetBoolean(3)});
        return Ok(items);
    }
    public sealed record Preference(bool Autorizado);
    [HttpPut("{prestadorId:int}/{categoria}")]
    public async Task<IActionResult> Update(int prestadorId,string categoria,[FromBody] Preference preference)
    {
        if(!User.TryGetUsuarioId(out var cliente))return Unauthorized();
        categoria=categoria.ToUpperInvariant();
        if(prestadorId<=0 || categoria is not ("UTILIDADE" or "MARKETING"))return BadRequest();
        var ct=HttpContext.RequestAborted;
        await using var db=new NpgsqlConnection(_config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        await using(var cmd=new NpgsqlCommand(@"
 INSERT INTO whatsapp_consentimentos(usuario_id,cliente_usuario_id,categoria,autorizado,origem)
 SELECT @prestador,@cliente,@categoria,@autorizado,'CLIENTE_NEXOELO'
 WHERE EXISTS(SELECT 1 FROM agendamentos a JOIN clientes c ON c.id_cliente=a.cliente_fk
 JOIN servicos s ON s.id_servico=a.servico_fk JOIN usuarios u ON u.id_usuario=s.usuario_fk
 WHERE c.usuario_fk=@cliente AND s.usuario_fk=@prestador AND u.tipo_usuario IN ('EMPRESA','AUTONOMO'))
 ON CONFLICT(usuario_id,cliente_usuario_id,categoria) DO UPDATE SET
 autorizado=excluded.autorizado,origem=excluded.origem,atualizado_em=now()",db,tx))
        {
            cmd.Parameters.AddWithValue("prestador",prestadorId);cmd.Parameters.AddWithValue("cliente",cliente);
            cmd.Parameters.AddWithValue("categoria",categoria);cmd.Parameters.AddWithValue("autorizado",preference.Autorizado);
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)return NotFound();
        }
        if(!preference.Autorizado)
        {
            await using var cmd=new NpgsqlCommand(@"
 UPDATE whatsapp_fila SET estado='CANCELADO',atualizado_em=now()
 WHERE usuario_id=@prestador AND cliente_usuario_id=@cliente AND estado='PREPARADO'
 AND ((@categoria='MARKETING' AND evento='RECUPERACAO') OR (@categoria='UTILIDADE' AND evento<>'RECUPERACAO'))",db,tx);
            cmd.Parameters.AddWithValue("prestador",prestadorId);cmd.Parameters.AddWithValue("cliente",cliente);cmd.Parameters.AddWithValue("categoria",categoria);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Ok(new {categoria,autorizado=preference.Autorizado});
    }
}
