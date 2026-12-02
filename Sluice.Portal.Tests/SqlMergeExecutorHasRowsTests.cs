using Microsoft.Data.SqlClient;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Prueba en vivo de HasRowsAsync (elegir el modo de carga sin un COUNT_BIG de la tabla) y de las claves
// de borrado por lotes contra SQL Server real. Necesita SQL Server (SLUICE_TEST_SQL, ver SqlFactAttribute).
public sealed class SqlMergeExecutorHasRowsTests
{
    private static string ConnStr => SqlFactAttribute.RequireConnectionString();

    private const string Schema = "dbo";
    private const string Entity = "has_rows_it_test";
    private const SqlServerVersion SqlVersion = SqlServerVersion.SqlServer2022;

    private static CdmEntitySchema TableSchema() => new()
    {
        EntityName = Entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(100)", IsNullable = true },
        ],
    };

    [SqlFact]
    public async Task HasRowsAsync_is_false_for_an_empty_table_and_true_once_it_has_a_row()
    {
        var merge = new SqlMergeExecutor();
        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        await DropIfExistsAsync(conn);
        try
        {
            await merge.EnsureTableAsync(conn, Schema, Entity, TableSchema(), SqlVersion);
            Assert.False(await merge.HasRowsAsync(conn, Schema, Entity, SqlVersion));

            await merge.MergeEntityAsync(conn, Schema, Entity, TableSchema(),
                [new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["Name"] = "x" }], SqlVersion);

            Assert.True(await merge.HasRowsAsync(conn, Schema, Entity, SqlVersion));
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    // Dos lotes de claves de borrado seguidos sobre la misma conexión (como los manda ahora la etapa SQL):
    // cada uno borra las suyas y las demás filas quedan.
    [SqlFact]
    public async Task DeleteKeysAsync_in_consecutive_batches_deletes_each_batch()
    {
        var merge = new SqlMergeExecutor();
        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        await DropIfExistsAsync(conn);
        try
        {
            var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToList();
            await merge.EnsureTableAsync(conn, Schema, Entity, TableSchema(), SqlVersion);
            await merge.MergeEntityAsync(conn, Schema, Entity, TableSchema(),
                ids.Select(id => new Dictionary<string, object?> { ["Id"] = id, ["Name"] = "x" }).ToList(), SqlVersion);

            var first = await merge.DeleteKeysAsync(conn, Schema, Entity, TableSchema(), [ids[0], ids[1]], SqlVersion);
            var second = await merge.DeleteKeysAsync(conn, Schema, Entity, TableSchema(), [ids[2]], SqlVersion);

            Assert.Equal((2, 1), (first, second));
            Assert.Equal(2, await merge.CountRowsAsync(conn, Schema, Entity, SqlVersion));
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
}
