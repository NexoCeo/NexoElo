using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using SaaS.Domain.Models;

namespace SaaS.Api.Services;

// Repasses de saldo liquidado, exclusivamente para a chave CPF/CNPJ do titular
// cadastrado na subconta. Exige autorização expressa e habilitação operacional.
public sealed class AsaasRepasses(IConfiguration config, ILogger<AsaasRepasses> logger)
{
    private AsaasAgendamentos Asaas => new(config);
    public bool Habilitado => config.GetValue<bool>("Asaas:RepassesAutomaticosHabilitados")
        && config.GetValue<bool>("Asaas:RepassesPixSemTarifaConfirmados") && config.GetValue<decimal>("Asaas:RepasseMaximoDiario",0)>0;
    private async Task<NpgsqlConnection> Open(CancellationToken ct=default)
    {
        var conn=new NpgsqlConnection(config.GetConnectionString("DefaultConnection"));
        try { await conn.OpenAsync(ct); return conn; } catch { await conn.DisposeAsync(); throw; }
    }
    private sealed record Conta(string Id,string Key,string Documento,string? TipoEmpresa);
    private async Task<Conta?> ObterConta(NpgsqlConnection conn,int id)
    {
        await using var cmd=new NpgsqlCommand(@"SELECT C.asaas_account_id,C.asaas_key_cipher,D.dados_cipher
           FROM configuracoes_pagamento_asaas C JOIN dados_cadastrais_asaas D ON D.usuario_fk=C.usuario_fk AND D.ambiente=C.ambiente
           WHERE C.usuario_fk=@id AND C.ambiente=@ambiente AND C.asaas_account_id IS NOT NULL AND C.asaas_key_cipher IS NOT NULL",conn);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("ambiente",Asaas.Ambiente);
        await using var rd=await cmd.ExecuteReaderAsync();
        if(!await rd.ReadAsync())return null;
        using var doc=JsonDocument.Parse(Asaas.Decifrar(rd.GetString(2),id,"cadastro"));
        var documento=AsaasAgendamentos.Digitos(AsaasAgendamentos.Texto(doc.RootElement,"CpfCnpj"));
        if(documento.Length is not (11 or 14))return null;
        return new(rd.GetString(0),Asaas.Decifrar(rd.GetString(1),id),documento,AsaasAgendamentos.Texto(doc.RootElement,"TipoEmpresa"));
    }
    public async Task<object> Consultar(int id)
    {
        await using var conn=await Open();
        var conta=await ObterConta(conn,id);
        if(conta is null)return new {Habilitado,ContaDisponivel=false,Ativo=false};
        bool ativo=false;string? ultimoStatus=null;decimal? ultimoValor=null;
        await using(var cmd=new NpgsqlCommand(@"SELECT ativo FROM asaas_repasses_config WHERE usuario_fk=@id AND ambiente=@a AND conta_asaas=@c",conn))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("a",Asaas.Ambiente);cmd.Parameters.AddWithValue("c",conta.Id);
            ativo=(await cmd.ExecuteScalarAsync()) is true;
        }
        await using(var cmd=new NpgsqlCommand(@"SELECT status,valor_centavos FROM asaas_repasses WHERE usuario_fk=@id AND ambiente=@a AND conta_asaas=@c ORDER BY atualizado_em DESC LIMIT 1",conn))
        {
            cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("a",Asaas.Ambiente);cmd.Parameters.AddWithValue("c",conta.Id);
            await using var rd=await cmd.ExecuteReaderAsync();
            if(await rd.ReadAsync()){ultimoStatus=rd.GetString(0);ultimoValor=rd.GetInt64(1)/100m;}
        }
        decimal? saldo=null;
        try { saldo=await Saldo(conta.Key); } catch(Exception ex) { logger.LogWarning("Saldo Asaas indisponível para {Id}: {Tipo}",id,ex.GetType().Name); }
        return new {Habilitado,ContaDisponivel=true,Ativo=ativo,Saldo=saldo,TipoChave=conta.Documento.Length==11?"CPF":"CNPJ",
            ChaveMascarada="***"+conta.Documento[^4..],UltimoStatus=ultimoStatus,UltimoValor=ultimoValor,
            Elegivel=conta.TipoEmpresa!="MEI"};
    }
    public async Task Configurar(int id,bool ativo,bool autorizou)
    {
        await using var conn=await Open();
        await using var tx=await conn.BeginTransactionAsync();
        await using(var locker=new NpgsqlCommand("SELECT pg_advisory_xact_lock(8743,@id)",conn,tx))
        {locker.Parameters.AddWithValue("id",id);await locker.ExecuteNonQueryAsync();}
        var conta=await ObterConta(conn,id)??throw new ArgumentException("Conta recebedora indisponível.");
        if(ativo)
        {
            if(!Habilitado || !autorizou)throw new ArgumentException("Repasses automáticos ainda não habilitados ou não autorizados.");
            if(conta.TipoEmpresa=="MEI")throw new ArgumentException("Repasses automáticos para MEI dependem de autorização específica do Asaas.");
            if(!SituacaoAsaas.Ler(await Asaas.Chamar(HttpMethod.Get,"myAccount/status",conta.Key)).Aprovada)
                throw new ArgumentException("A conta ainda não foi aprovada.");
            // Uma chave CPF/CNPJ só pode estar vinculada ao respectivo titular.
            var tipo=conta.Documento.Length==11?"CPF":"CNPJ";
            var resposta=await Asaas.Chamar(HttpMethod.Get,"pix/addressKeys/external?type="+tipo+"&key="+Uri.EscapeDataString(conta.Documento),conta.Key);
            if(resposta.ValueKind!=JsonValueKind.Object || !resposta.EnumerateObject().Any())
                throw new ArgumentException("Não foi possível verificar a chave Pix do titular.");
        }
        await using var cmd=new NpgsqlCommand(@"INSERT INTO asaas_repasses_config(usuario_fk,ambiente,conta_asaas,destino_cipher,ativo)
            VALUES(@id,@a,@c,@d,@ativo) ON CONFLICT(usuario_fk,ambiente) DO UPDATE SET conta_asaas=EXCLUDED.conta_asaas,
            destino_cipher=EXCLUDED.destino_cipher,ativo=EXCLUDED.ativo,autorizado_em=NOW()",conn);
        cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("a",Asaas.Ambiente);cmd.Parameters.AddWithValue("c",conta.Id);
        cmd.Parameters.AddWithValue("d",Asaas.Cifrar(conta.Documento,id,"repasse"));cmd.Parameters.AddWithValue("ativo",ativo);
        await cmd.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }
    private async Task<decimal> Saldo(string key)
    {
        var data=await Asaas.Chamar(HttpMethod.Get,"finance/balance",key);
        if(!data.TryGetProperty("balance",out var b)||!b.TryGetDecimal(out var saldo))throw new InvalidOperationException("Saldo inválido.");
        return saldo;
    }
    private static string Status(JsonElement data)=>AsaasAgendamentos.Texto(data,"status") switch
    { "DONE"=>"CONCLUIDO", "FAILED" or "CANCELLED"=>"FALHOU", _=>"PENDENTE" };
    private async Task Atualizar(NpgsqlConnection conn,string referencia,string status,string? transferId)
    {
        await using var cmd=new NpgsqlCommand(@"UPDATE asaas_repasses SET status=@s,transferencia_id=COALESCE(@t,transferencia_id),atualizado_em=NOW()
          WHERE referencia=@r AND status NOT IN ('CONCLUIDO','FALHOU')",conn);
        cmd.Parameters.AddWithValue("r",referencia);cmd.Parameters.AddWithValue("s",status);
        cmd.Parameters.Add("t",NpgsqlDbType.Varchar).Value=(object?)transferId??DBNull.Value;
        await cmd.ExecuteNonQueryAsync();
    }
    public async Task Processar(CancellationToken ct)
    {
        if(!Habilitado||!Asaas.Habilitado)return;
        var ids=new List<int>();
        await using(var conn=await Open(ct))
        await using(var cmd=new NpgsqlCommand(@"SELECT usuario_fk FROM asaas_repasses_config WHERE ambiente=@a AND ativo
            UNION SELECT usuario_fk FROM asaas_repasses WHERE ambiente=@a AND status='PENDENTE'",conn))
        {
            cmd.Parameters.AddWithValue("a",Asaas.Ambiente);
            await using var rd=await cmd.ExecuteReaderAsync(ct);while(await rd.ReadAsync(ct))ids.Add(rd.GetInt32(0));
        }
        foreach(var id in ids)
        {
            if(ct.IsCancellationRequested)break;
            try { await ProcessarTitular(id,ct); } catch(Exception ex) { logger.LogWarning("Repasse Asaas {Id}: {Tipo}",id,ex.GetType().Name); }
        }
    }
    private async Task ProcessarTitular(int id,CancellationToken ct)
    {
        await using var conn=await Open(ct);
        // Serializa configuração e execução entre instâncias. A reserva persiste
        // antes da chamada externa; resultado ambíguo nunca é reenviado.
        await using(var locker=new NpgsqlCommand("SELECT pg_try_advisory_lock(8743,@id)",conn))
        {locker.Parameters.AddWithValue("id",id);if(await locker.ExecuteScalarAsync(ct) is not true)return;}
        try
        {
            var conta=await ObterConta(conn,id);if(conta is null)return;
            string? referencia=null,transferencia=null,status=null;
            await using(var q=new NpgsqlCommand(@"SELECT referencia,transferencia_id,status FROM asaas_repasses
                WHERE usuario_fk=@id AND ambiente=@a AND status IN ('ENVIANDO','PENDENTE','INCERTO')",conn))
            {
                q.Parameters.AddWithValue("id",id);q.Parameters.AddWithValue("a",Asaas.Ambiente);
                await using var rd=await q.ExecuteReaderAsync(ct);
                if(await rd.ReadAsync(ct)){referencia=rd.GetString(0);transferencia=rd.IsDBNull(1)?null:rd.GetString(1);status=rd.GetString(2);}
            }
            if(referencia is not null)
            {
                if(status=="PENDENTE" && transferencia is not null)
                {
                    var atual=await Asaas.Chamar(HttpMethod.Get,"transfers/"+Uri.EscapeDataString(transferencia),conta.Key);
                    await Atualizar(conn,referencia,Status(atual),transferencia);
                }
                return;
            }
            if(conta.TipoEmpresa=="MEI")return;
            string? destino=null;
            await using(var cmd=new NpgsqlCommand(@"SELECT destino_cipher FROM asaas_repasses_config WHERE usuario_fk=@id AND ambiente=@a AND conta_asaas=@c AND ativo",conn))
            {
                cmd.Parameters.AddWithValue("id",id);cmd.Parameters.AddWithValue("a",Asaas.Ambiente);cmd.Parameters.AddWithValue("c",conta.Id);
                if(await cmd.ExecuteScalarAsync(ct) is string cipher)destino=Asaas.Decifrar(cipher,id,"repasse");
            }
            if(destino!=conta.Documento)return;
            if(!SituacaoAsaas.Ler(await Asaas.Chamar(HttpMethod.Get,"myAccount/status",conta.Key)).Aprovada)return;
            // Apenas saldo disponível e autorização de repasse integral.
            // Limite por execução definido pelo operador; não presumir tarifas gratuitas.
            var limite=config.GetValue<decimal>("Asaas:RepasseMaximoDiario",0);
            if(limite<=0)return;
            var taxas=await Asaas.Chamar(HttpMethod.Get,"myAccount/fees/",conta.Key);
            if(!AsaasTarifas.TransferenciaPixSemTarifa(taxas,DateTimeOffset.UtcNow))return;
            var saldo=await Saldo(conta.Key);
            var cents=checked((long)decimal.Floor(Math.Min(saldo,limite)*100m));
            if(cents<100)return;
            referencia="nexo-repasse-"+Guid.NewGuid().ToString("N");
            await using(var reserve=new NpgsqlCommand(@"INSERT INTO asaas_repasses(referencia,usuario_fk,ambiente,conta_asaas,dia,valor_centavos,status)
                VALUES(@r,@id,@a,@c,(now() AT TIME ZONE 'America/Sao_Paulo')::date,@v,'ENVIANDO') ON CONFLICT DO NOTHING",conn))
            {
                reserve.Parameters.AddWithValue("r",referencia);reserve.Parameters.AddWithValue("id",id);reserve.Parameters.AddWithValue("a",Asaas.Ambiente);
                reserve.Parameters.AddWithValue("c",conta.Id);reserve.Parameters.AddWithValue("v",cents);
                if(await reserve.ExecuteNonQueryAsync(ct)!=1)return;
            }
            try
            {
                var result=await Asaas.Chamar(HttpMethod.Post,"transfers",conta.Key,new {value=cents/100m,pixAddressKey=destino,
                    pixAddressKeyType=destino.Length==11?"CPF":"CNPJ",operationType="PIX",externalReference=referencia,description="Repasse automático NexoElo"});
                var tid=AsaasAgendamentos.Texto(result,"id")??throw new InvalidOperationException("Transferência sem ID.");
                await Atualizar(conn,referencia,Status(result),tid);
            }
            catch(AsaasFalha ex) when(ex.Status is 400 or 401 or 403 or 422) { await Atualizar(conn,referencia,"FALHOU",null); }
            catch { await Atualizar(conn,referencia,"INCERTO",null);throw; }
        }
        finally
        {
            await using var unlock=new NpgsqlCommand("SELECT pg_advisory_unlock(8743,@id)",conn);
            unlock.Parameters.AddWithValue("id",id);await unlock.ExecuteScalarAsync();
        }
    }
}

public sealed class AsaasRepassesWorker(AsaasRepasses repasses, ILogger<AsaasRepassesWorker> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(15));
        while(!stoppingToken.IsCancellationRequested)
        {
            try { await repasses.Processar(stoppingToken); }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Rotina de repasses Asaas: {Tipo}",ex.GetType().Name);}
            if(!await timer.WaitForNextTickAsync(stoppingToken))break;
        }
    }
}
