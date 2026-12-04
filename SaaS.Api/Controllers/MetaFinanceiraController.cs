using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using SaaS.Api.Security;
using SaaS.Application.Interfaces.Repositories;

namespace SaaS.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Roles = "EMPRESA,AUTONOMO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class MetaFinanceiraController(
    IConfiguration configuration,
    IVinculoRepository vinculos) : ControllerBase
{
    public sealed record MetaInput(decimal Valor);

    // Idempotent schema migration; zero identifies the account-wide goal.
    public const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS metas_financeiras (
            usuario_id INTEGER NOT NULL REFERENCES usuarios(id_usuario) ON DELETE CASCADE,
            profissional_id INTEGER NOT NULL DEFAULT 0 CHECK (profissional_id >= 0),
            inicio DATE NOT NULL,
            fim DATE NOT NULL,
            valor NUMERIC(11,2) NOT NULL CHECK (valor > 0),
            atualizado_em TIMESTAMPTZ NOT NULL DEFAULT now(),
            PRIMARY KEY (usuario_id, profissional_id, inicio, fim),
            CHECK (fim >= inicio AND fim - inicio <= 731)
        );
        """;

    public static async Task GarantirTabelaAsync(IConfiguration config, CancellationToken cancellationToken = default)
    {
        await using var db = new NpgsqlConnection(config.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(cancellationToken);
        await using var transaction = await db.BeginTransactionAsync(cancellationToken);
        await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(59328407136482301)", db, transaction))
            await lockCommand.ExecuteNonQueryAsync(cancellationToken);
        await using (var cmd = new NpgsqlCommand(SchemaSql, db, transaction))
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static bool PeriodoValido(DateOnly? inicio, DateOnly? fim, int profissionalId) =>
        inicio.HasValue && fim.HasValue && profissionalId >= 0 &&
        fim.Value.DayNumber >= inicio.Value.DayNumber &&
        fim.Value.DayNumber - inicio.Value.DayNumber <= 731;

    private async Task<bool> PodeAcessarAsync(int usuarioId, int profissionalId)
    {
        if (profissionalId == 0) return true;
        if (User.IsInRole("AUTONOMO")) return profissionalId == usuarioId;
        var vinculo = await vinculos.ObterVinculoAtualDoProfissionalAsync(profissionalId);
        return vinculo?.EmpresaId == usuarioId && vinculo.VinculoStatus == "APROVADO";
    }

    [HttpGet]
    public async Task<IActionResult> Obter(
        [FromQuery] DateOnly? inicio, [FromQuery] DateOnly? fim,
        CancellationToken cancellationToken, [FromQuery] int profissionalId = 0)
    {
        if (!User.TryGetUsuarioId(out var usuarioId)) return Unauthorized();
        if (!PeriodoValido(inicio, fim, profissionalId))
            return BadRequest(new { erro = "Periodo ou profissional invalido." });
        if (!await PodeAcessarAsync(usuarioId, profissionalId)) return Forbid();

        await using var db = new NpgsqlConnection(configuration.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            SELECT valor FROM metas_financeiras
            WHERE usuario_id = @usuario AND profissional_id = @profissional
                AND inicio = @inicio AND fim = @fim
            """, db);
        AdicionarChave(cmd, usuarioId, profissionalId, inicio!.Value, fim!.Value);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return Ok(new { Valor = result is decimal valor ? (decimal?)valor : null });
    }

    [HttpPut]
    public async Task<IActionResult> Salvar(
        [FromQuery] DateOnly? inicio, [FromQuery] DateOnly? fim,
        [FromBody] MetaInput input, CancellationToken cancellationToken,
        [FromQuery] int profissionalId = 0)
    {
        if (!User.TryGetUsuarioId(out var usuarioId)) return Unauthorized();
        if (!PeriodoValido(inicio, fim, profissionalId) || input == null ||
            input.Valor < 0.01m || input.Valor > 999999999.99m ||
            decimal.Round(input.Valor, 2) != input.Valor)
            return BadRequest(new { erro = "Informe uma meta valida, com ate duas casas decimais." });
        if (!await PodeAcessarAsync(usuarioId, profissionalId)) return Forbid();

        await using var db = new NpgsqlConnection(configuration.GetConnectionString("DefaultConnection"));
        await db.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO metas_financeiras (usuario_id, profissional_id, inicio, fim, valor)
            VALUES (@usuario, @profissional, @inicio, @fim, @valor)
            ON CONFLICT (usuario_id, profissional_id, inicio, fim)
            DO UPDATE SET valor = EXCLUDED.valor, atualizado_em = now()
            RETURNING valor
            """, db);
        AdicionarChave(cmd, usuarioId, profissionalId, inicio!.Value, fim!.Value);
        cmd.Parameters.AddWithValue("valor", NpgsqlTypes.NpgsqlDbType.Numeric, input.Valor);
        var valor = (decimal)(await cmd.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Meta nao persistida."));
        return Ok(new { Valor = valor });
    }

    private static void AdicionarChave(NpgsqlCommand cmd, int usuarioId, int profissionalId, DateOnly inicio, DateOnly fim)
    {
        cmd.Parameters.AddWithValue("usuario", usuarioId);
        cmd.Parameters.AddWithValue("profissional", profissionalId);
        cmd.Parameters.AddWithValue("inicio", NpgsqlTypes.NpgsqlDbType.Date, inicio);
        cmd.Parameters.AddWithValue("fim", NpgsqlTypes.NpgsqlDbType.Date, fim);
    }
}
