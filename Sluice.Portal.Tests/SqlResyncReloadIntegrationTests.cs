using Microsoft.Data.SqlClient;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Prueba en vivo del re-sync en modo Reload contra un SQL Server real (no mocks): upsert del
// "parquet" + borrado de huérfanas. Verifica las dos direcciones de divergencia a la vez:
//  - source > dest: una fila nueva (C) que falta en SQL se inserta.
//  - dest > source: una fila huérfana (ORPHAN) que ya no está en el origen se borra.
//  - además, una fila existente (A) se actualiza (upsert).
// Necesita SQL Server (SLUICE_TEST_SQL, ver SqlFactAttribute): sin la variable sale Skipped en
// local; en CI se ejecuta contra el servicio mssql del workflow. Para correrlo en local:
//   docker run -d --name mssql -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=... -p 14333:1433 \
//     mcr.microsoft.com/mssql/server:2022-latest
//   SLUICE_TEST_SQL="Server=127.0.0.1,14333;Database=master;User Id=sa;Password=...;TrustServerCertificate=True;Encrypt=False" \
//     dotnet test --filter SqlResyncReloadIntegrationTests
public sealed class SqlResyncReloadIntegrationTests
{
    private static string ConnStr => SqlFactAttribute.RequireConnectionString();

    private const string Schema = "dbo";
    private const string Entity = "resync_it_test";

    private static readonly Guid IdA = new("11111111-1111-1111-1111-111111111111");
    private static readonly Guid IdOrphan = new("22222222-2222-2222-2222-222222222222");
    private static readonly Guid IdC = new("33333333-3333-3333-3333-333333333333");

    private static CdmEntitySchema TableSchema() => new()
    {
        EntityName = Entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(100)", IsNullable = true },
        ],
    };

    private static Dictionary<string, object?> Row(Guid id, string name) =>
        new() { ["Id"] = id, ["Name"] = name };

    [SqlFact]
    public async Task ReloadResync_UpsertsMissing_UpdatesExisting_AndDeletesOrphans()
    {
        var merge = new SqlMergeExecutor();
        var schema = TableSchema();

        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();

        await DropIfExistsAsync(conn);
        try
        {
            const SqlServerVersion sqlVersion = SqlServerVersion.SqlServer2022;
            await merge.EnsureTableAsync(conn, Schema, Entity, schema, sqlVersion);

            // Estado "viejo" en SQL: A (se actualizará) + ORPHAN (ya no está en el origen).
            await merge.MergeEntityAsync(conn, Schema, Entity, schema,
                [Row(IdA, "old-A"), Row(IdOrphan, "ghost")], sqlVersion);
            Assert.Equal(2, await merge.CountRowsAsync(conn, Schema, Entity, sqlVersion));

            // Origen actual (parquet consolidado): A (actualizado) + C (nuevo). ORPHAN ya no existe.
            var sourceRows = new List<Dictionary<string, object?>> { Row(IdA, "new-A"), Row(IdC, "added-C") };
            var sourceKeys = new List<object?> { IdA, IdC };

            // --- Re-sync Reload: upsert + borrado de huérfanas (lo que hace SqlExecutor) ---
            await merge.MergeEntityAsync(conn, Schema, Entity, schema, sourceRows, sqlVersion);
            // Tras el upsert: A actualizado, C insertado, ORPHAN aún presente (upsert no borra).
            Assert.Equal(3, await merge.CountRowsAsync(conn, Schema, Entity, sqlVersion));

            var deleted = await merge.DeleteOrphansAsync(conn, Schema, Entity, schema, sourceKeys, sqlVersion);

            // --- Verificación: SQL == origen exactamente ---
            Assert.Equal(1, deleted);                                              // solo ORPHAN borrado
            Assert.Equal(2, await merge.CountRowsAsync(conn, Schema, Entity, sqlVersion));     // SQL == parquet
            Assert.Equal("new-A", await NameOfAsync(conn, IdA));                   // upsert actualizó A
            Assert.True(await ExistsAsync(conn, IdC));                             // C insertado
            Assert.False(await ExistsAsync(conn, IdOrphan));                       // huérfana eliminada
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    // Lo que hace SqlExecutor en un Reload: las claves llegan a la #keys en varios lotes (uno por
    // MERGE) y la #keys sobrevive a los #stg_ de cada lote; al final solo se borra la huérfana.
    [SqlFact]
    public async Task ReloadResync_with_keys_sent_in_several_batches_deletes_only_the_orphan()
    {
        var merge = new SqlMergeExecutor();
        var schema = TableSchema();

        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();

        await DropIfExistsAsync(conn);
        try
        {
            const SqlServerVersion sqlVersion = SqlServerVersion.SqlServer2022;
            await merge.EnsureTableAsync(conn, Schema, Entity, schema, sqlVersion);
            var keyTablesBefore = await TempKeyTablesAsync(conn);
            var many = Enumerable.Range(0, SqlMergeExecutor.BatchSize + 5).Select(_ => Guid.NewGuid()).ToList();
            await merge.MergeEntityAsync(conn, Schema, Entity, schema,
                [Row(IdA, "old-A"), Row(IdOrphan, "ghost"), .. many.Select(id => Row(id, "x"))], sqlVersion);

            int deleted;
            await using (var keys = merge.CreateSourceKeySink(conn, Schema, Entity, schema, sqlVersion))
            {
                foreach (var chunk in many.Chunk(SqlMergeExecutor.BatchSize))
                {
                    await merge.MergeEntityAsync(conn, Schema, Entity, schema, [.. chunk.Select(id => Row(id, "y"))], sqlVersion);
                    await keys.AddAsync([.. chunk.Cast<object?>()]);
                }

                await merge.MergeEntityAsync(conn, Schema, Entity, schema, [Row(IdA, "new-A"), Row(IdC, "added-C")], sqlVersion);
                await keys.AddAsync([IdA, IdC]);

                Assert.Equal(many.Count + 2, keys.Count);
                // La de este sink sigue viva: el conteo ve las de la sesión (si no, la comprobación
                // final de que se borró no probaría nada).
                Assert.Equal(keyTablesBefore + 1, await TempKeyTablesAsync(conn));
                deleted = await keys.DeleteOrphansAsync();
            }

            Assert.Equal(1, deleted);
            Assert.Equal(many.Count + 2, await merge.CountRowsAsync(conn, Schema, Entity, sqlVersion));
            Assert.False(await ExistsAsync(conn, IdOrphan));
            Assert.Equal("new-A", await NameOfAsync(conn, IdA));
            Assert.True(await ExistsAsync(conn, IdC));
            Assert.Equal(keyTablesBefore, await TempKeyTablesAsync(conn));
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    // La entidad falla con la sesión SQL ya rota (la conexión aún dice Open): cerrar el sink no debe
    // lanzar, porque taparía la excepción original (y su código, o una cancelación del worker).
    [SqlFact]
    public async Task Disposing_the_key_sink_on_a_dead_session_does_not_throw()
    {
        var merge = new SqlMergeExecutor();
        var schema = TableSchema();

        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        var keys = merge.CreateSourceKeySink(conn, Schema, Entity, schema, SqlServerVersion.SqlServer2022);
        await keys.AddAsync([IdA]);

        await using (var killer = new SqlConnection(ConnStr))
        {
            await killer.OpenAsync();
            await using var spid = conn.CreateCommand();
            spid.CommandText = "SELECT @@SPID";
            var id = Convert.ToInt32(await spid.ExecuteScalarAsync());
            await using var kill = killer.CreateCommand();
            kill.CommandText = $"KILL {id}";
            await kill.ExecuteNonQueryAsync();
        }

        Assert.Equal(System.Data.ConnectionState.Open, conn.State);
        await keys.DisposeAsync();
    }

    // DeleteMode.Delete: DeleteKeysAsync borra exactamente los Id dados (filas borradas en F&O).
    [SqlFact]
    public async Task DeleteKeys_RemovesOnlyTheGivenIds()
    {
        var merge = new SqlMergeExecutor();
        var schema = TableSchema();

        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();

        await DropIfExistsAsync(conn);
        try
        {
            const SqlServerVersion sqlVersion = SqlServerVersion.SqlServer2022;
            await merge.EnsureTableAsync(conn, Schema, Entity, schema, sqlVersion);
            await merge.MergeEntityAsync(conn, Schema, Entity, schema,
                [Row(IdA, "A"), Row(IdOrphan, "deleted-in-fno"), Row(IdC, "C")], sqlVersion);

            var deleted = await merge.DeleteKeysAsync(conn, Schema, Entity, schema, [IdOrphan], sqlVersion);

            Assert.Equal(1, deleted);
            Assert.False(await ExistsAsync(conn, IdOrphan));
            Assert.True(await ExistsAsync(conn, IdA));
            Assert.True(await ExistsAsync(conn, IdC));
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    private static async Task DropIfExistsAsync(SqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF OBJECT_ID('[{Schema}].[{Entity}]','U') IS NOT NULL DROP TABLE [{Schema}].[{Entity}];";
        await cmd.ExecuteNonQueryAsync();
    }

    // #keys_ vivas de ESTA sesión: OBJECT_ID solo resuelve las temporales propias. Contar las de
    // cualquier sesión hacía fallar el test cuando otro test de SQL creaba o borraba la suya a la vez.
    // El nombre es #keys_ + un Guid en formato N (38 caracteres); tempdb lo guarda con relleno detrás.
    private static async Task<int> TempKeyTablesAsync(SqlConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM tempdb.sys.tables t WHERE t.name LIKE '#keys[_]%' AND t.object_id = OBJECT_ID('tempdb..' + LEFT(t.name, 38))";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task<bool> ExistsAsync(SqlConnection conn, Guid id)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(1) FROM [{Schema}].[{Entity}] WHERE [Id] = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync()) > 0;
    }

    private static async Task<string?> NameOfAsync(SqlConnection conn, Guid id)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT [Name] FROM [{Schema}].[{Entity}] WHERE [Id] = @id";
        cmd.Parameters.AddWithValue("@id", id);
        return (await cmd.ExecuteScalarAsync()) as string;
    }
}
