using Microsoft.Extensions.Configuration;
using SaaS.Domain.Models;
using SaaS.Domain.Enums;
using SaaS.Domain.Rules;
using SaaS.Application.Interfaces.Repositories;
using Npgsql;

namespace SaaS.Infrastructure.Persistence.Repositories
{
    public class AssinaturaRepository : IAssinaturaRepository
    {
        private readonly string _connectionString;
        private readonly IConfiguration _configuration;

        public AssinaturaRepository(IConfiguration configuration)
        {
            _configuration = configuration;
            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? throw new ArgumentNullException(nameof(configuration), "Connection string nao pode ser nula.");
        }

        public async Task<StatusAssinatura> ObterStatusAssinatura(int usuarioId)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                SELECT A.STATUS_ASSINATURA
                FROM ASSINATURAS A
                WHERE A.USUARIO_FK = @Id";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", usuarioId);

            var result = await command.ExecuteScalarAsync();
            return StatusAssinaturaExtensions.FromDatabaseValue(result?.ToString());
        }

        public async Task<UsuarioAssinaturaInfoModel?> ObterAssinaturaUsuario(int usuarioId)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                SELECT
                    U.ID_USUARIO,
                    U.NOME_USUARIO,
                    U.EMAIL_USUARIO,
                    COALESCE(A.STATUS_ASSINATURA, 'NAO_ATIVA') AS STATUS_ASSINATURA,
                    A.DATA_FIM_ASSINATURA,
                    A.STRIPE_CUSTOMER_ID,
                    A.STRIPE_SUBSCRIPTION_ID,
                    A.STRIPE_PRICE_ID,
                    A.DATA_INICIO_ASSINATURA,
                    U.DATA_CRIACAO_USUARIO
                FROM USUARIOS U
                LEFT JOIN ASSINATURAS A ON A.USUARIO_FK = U.ID_USUARIO
                WHERE U.ID_USUARIO = @Id";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Id", usuarioId);

            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
                return null;

            return new UsuarioAssinaturaInfoModel
            {
                UsuarioId = reader.GetInt32(reader.GetOrdinal("ID_USUARIO")),
                Nome = reader.GetString(reader.GetOrdinal("NOME_USUARIO")),
                Email = GetNullableString(reader, "EMAIL_USUARIO"),
                Status = StatusAssinaturaExtensions.FromDatabaseValue(GetNullableString(reader, "STATUS_ASSINATURA")),
                DataFimAssinatura = GetNullableDateTime(reader, "DATA_FIM_ASSINATURA"),
                StripeCustomerId = GetNullableString(reader, "STRIPE_CUSTOMER_ID"),
                StripeSubscriptionId = GetNullableString(reader, "STRIPE_SUBSCRIPTION_ID"),
                StripePriceId = GetNullableString(reader, "STRIPE_PRICE_ID"),
                DataInicioAssinatura = GetNullableDateTime(reader, "DATA_INICIO_ASSINATURA"),
                DataCriacaoUsuario = GetNullableDateTime(reader, "DATA_CRIACAO_USUARIO")
            };
        }

        public async Task<bool> AtualizarStatusAssinatura(int usuarioId, StatusAssinatura novoStatus)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                INSERT INTO ASSINATURAS (USUARIO_FK, STATUS_ASSINATURA, DATA_ALTERACAO_ASSINATURA)
                SELECT ID_USUARIO, @Status, CURRENT_TIMESTAMP
                FROM USUARIOS
                WHERE ID_USUARIO = @Id
                ON CONFLICT (USUARIO_FK)
                DO UPDATE SET
                    STATUS_ASSINATURA = EXCLUDED.STATUS_ASSINATURA,
                    DATA_ALTERACAO_ASSINATURA = CURRENT_TIMESTAMP";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Status", novoStatus.ToDatabaseValue());
            command.Parameters.AddWithValue("@Id", usuarioId);

            var affected = await command.ExecuteNonQueryAsync();
            return affected > 0;
        }

        public async Task<bool> AtualizarClienteStripe(int usuarioId, string stripeCustomerId)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                INSERT INTO ASSINATURAS (USUARIO_FK, STATUS_ASSINATURA, STRIPE_CUSTOMER_ID, DATA_ALTERACAO_ASSINATURA)
                SELECT ID_USUARIO, @Status, @StripeCustomerId, CURRENT_TIMESTAMP
                FROM USUARIOS
                WHERE ID_USUARIO = @Id
                ON CONFLICT (USUARIO_FK)
                DO UPDATE SET
                    STRIPE_CUSTOMER_ID = EXCLUDED.STRIPE_CUSTOMER_ID,
                    DATA_ALTERACAO_ASSINATURA = CURRENT_TIMESTAMP";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Status", StatusAssinatura.NAO_ATIVA.ToDatabaseValue());
            command.Parameters.AddWithValue("@StripeCustomerId", stripeCustomerId);
            command.Parameters.AddWithValue("@Id", usuarioId);

            var affected = await command.ExecuteNonQueryAsync();
            return affected > 0;
        }

        public async Task<bool> AtualizarAssinaturaStripe(
            int usuarioId,
            StatusAssinatura status,
            string? stripeCustomerId,
            string? stripeSubscriptionId,
            string? stripePriceId,
            DateTime? dataFimAssinatura)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                INSERT INTO ASSINATURAS (
                    USUARIO_FK,
                    STATUS_ASSINATURA,
                    DATA_FIM_ASSINATURA,
                    STRIPE_CUSTOMER_ID,
                    STRIPE_SUBSCRIPTION_ID,
                    STRIPE_PRICE_ID,
                    PLANO_ASSINATURA,
                    DATA_ALTERACAO_ASSINATURA
                )
                SELECT
                    ID_USUARIO,
                    @Status,
                    @DataFimAssinatura,
                    @StripeCustomerId,
                    @StripeSubscriptionId,
                    @StripePriceId,
                    @Plano,
                    CURRENT_TIMESTAMP
                FROM USUARIOS
                WHERE ID_USUARIO = @Id
                ON CONFLICT (USUARIO_FK)
                DO UPDATE SET
                    STATUS_ASSINATURA = EXCLUDED.STATUS_ASSINATURA,
                    DATA_FIM_ASSINATURA = EXCLUDED.DATA_FIM_ASSINATURA,
                    STRIPE_CUSTOMER_ID = COALESCE(EXCLUDED.STRIPE_CUSTOMER_ID, ASSINATURAS.STRIPE_CUSTOMER_ID),
                    STRIPE_SUBSCRIPTION_ID = COALESCE(EXCLUDED.STRIPE_SUBSCRIPTION_ID, ASSINATURAS.STRIPE_SUBSCRIPTION_ID),
                    STRIPE_PRICE_ID = COALESCE(EXCLUDED.STRIPE_PRICE_ID, ASSINATURAS.STRIPE_PRICE_ID),
                    PLANO_ASSINATURA = CASE WHEN EXCLUDED.STRIPE_PRICE_ID IS NULL THEN ASSINATURAS.PLANO_ASSINATURA ELSE EXCLUDED.PLANO_ASSINATURA END,
                    DATA_ALTERACAO_ASSINATURA = CURRENT_TIMESTAMP
                WHERE ASSINATURAS.STRIPE_SUBSCRIPTION_ID IS NULL
                   OR ASSINATURAS.STRIPE_SUBSCRIPTION_ID = EXCLUDED.STRIPE_SUBSCRIPTION_ID
                   OR ASSINATURAS.STATUS_ASSINATURA IN ('CANCELADA', 'EXPIRADO', 'NAO_ATIVA')";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Status", status.ToDatabaseValue());
            command.Parameters.AddWithValue("@DataFimAssinatura", (object?)dataFimAssinatura ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripeCustomerId", (object?)stripeCustomerId ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripeSubscriptionId", (object?)stripeSubscriptionId ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripePriceId", NpgsqlTypes.NpgsqlDbType.Varchar, (object?)stripePriceId ?? DBNull.Value);
            command.Parameters.AddWithValue("@Plano", NpgsqlTypes.NpgsqlDbType.Varchar,
                (object?)PlanoAssinaturaCatalogo.ResolverPreco(stripePriceId, chave => _configuration[chave]) ?? DBNull.Value);
            command.Parameters.AddWithValue("@Id", usuarioId);

            var affected = await command.ExecuteNonQueryAsync();
            return affected > 0;
        }

        public async Task<bool> AtualizarAssinaturaPorStripeSubscriptionId(
            string stripeSubscriptionId,
            StatusAssinatura status,
            string? stripeCustomerId,
            string? stripePriceId,
            DateTime? dataFimAssinatura)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();

            const string sql = @"
                UPDATE ASSINATURAS
                SET STATUS_ASSINATURA = @Status,
                    DATA_FIM_ASSINATURA = @DataFimAssinatura,
                    STRIPE_CUSTOMER_ID = COALESCE(@StripeCustomerId, STRIPE_CUSTOMER_ID),
                    STRIPE_PRICE_ID = COALESCE(@StripePriceId, STRIPE_PRICE_ID),
                    PLANO_ASSINATURA = CASE WHEN @StripePriceId IS NULL THEN PLANO_ASSINATURA ELSE @Plano END,
                    DATA_ALTERACAO_ASSINATURA = CURRENT_TIMESTAMP
                WHERE STRIPE_SUBSCRIPTION_ID = @StripeSubscriptionId";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("@Status", status.ToDatabaseValue());
            command.Parameters.AddWithValue("@DataFimAssinatura", (object?)dataFimAssinatura ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripeCustomerId", (object?)stripeCustomerId ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripePriceId", NpgsqlTypes.NpgsqlDbType.Varchar, (object?)stripePriceId ?? DBNull.Value);
            command.Parameters.AddWithValue("@Plano", NpgsqlTypes.NpgsqlDbType.Varchar,
                (object?)PlanoAssinaturaCatalogo.ResolverPreco(stripePriceId, chave => _configuration[chave]) ?? DBNull.Value);
            command.Parameters.AddWithValue("@StripeSubscriptionId", stripeSubscriptionId);

            var affected = await command.ExecuteNonQueryAsync();
            return affected > 0;
        }

        public async Task<bool> WebhookJaProcessadoAsync(string eventId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM STRIPE_WEBHOOK_PROCESSADOS WHERE EVENT_ID=@id)",conn);
            cmd.Parameters.AddWithValue("id",eventId);
            return Convert.ToBoolean(await cmd.ExecuteScalarAsync());
        }

        public async Task MarcarWebhookProcessadoAsync(string eventId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO STRIPE_WEBHOOK_PROCESSADOS(EVENT_ID) VALUES(@id) ON CONFLICT DO NOTHING",conn);
            cmd.Parameters.AddWithValue("id",eventId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task<bool> ReservarCheckoutAsync(int usuarioId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO ASSINATURA_CHECKOUT_LOCK (USUARIO_FK, EXPIRA_EM)
                VALUES (@id, NOW() + INTERVAL '35 minutes')
                ON CONFLICT (USUARIO_FK) DO UPDATE
                SET EXPIRA_EM = EXCLUDED.EXPIRA_EM, STRIPE_SESSION_ID = NULL
                WHERE ASSINATURA_CHECKOUT_LOCK.EXPIRA_EM < NOW()
                RETURNING USUARIO_FK",conn);
            cmd.Parameters.AddWithValue("id",usuarioId);
            return await cmd.ExecuteScalarAsync()!=null;
        }

        public async Task<string?> ObterSessaoCheckoutAtivaAsync(int usuarioId)
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
                SELECT STRIPE_SESSION_ID FROM ASSINATURA_CHECKOUT_LOCK
                WHERE USUARIO_FK=@id AND EXPIRA_EM >= NOW()", conn);
            cmd.Parameters.AddWithValue("id", usuarioId);
            return await cmd.ExecuteScalarAsync() as string;
        }

        public async Task LiberarCheckoutAsync(int usuarioId)
        {
            await using var conn=new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd=new NpgsqlCommand("DELETE FROM ASSINATURA_CHECKOUT_LOCK WHERE USUARIO_FK=@id",conn);
            cmd.Parameters.AddWithValue("id",usuarioId);
            await cmd.ExecuteNonQueryAsync();
        }

        public async Task RegistrarSessaoCheckoutAsync(int usuarioId,string sessionId)
        {
            await using var conn=new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd=new NpgsqlCommand(@"
                UPDATE ASSINATURA_CHECKOUT_LOCK SET STRIPE_SESSION_ID=@sid
                WHERE USUARIO_FK=@id",conn);
            cmd.Parameters.AddWithValue("sid",sessionId);
            cmd.Parameters.AddWithValue("id",usuarioId);
            await cmd.ExecuteNonQueryAsync();
        }

        private static string? GetNullableString(NpgsqlDataReader reader, string column)
        {
            var ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }

        private static DateTime? GetNullableDateTime(NpgsqlDataReader reader, string column)
        {
            var ordinal = reader.GetOrdinal(column);
            return reader.IsDBNull(ordinal) ? null : reader.GetDateTime(ordinal);
        }
    }
}
