using Microsoft.Data.SqlClient;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// EnsureTableAsync amplía a NVARCHAR(MAX) las columnas de texto con longitud fija. Con SQL Server
// real (SLUICE_TEST_SQL, ver SqlFactAttribute).
public sealed class SqlExpandStringColumnsIntegrationTests
{
    private static string ConnStr => SqlFactAttribute.RequireConnectionString();

    private const string Schema = "dbo";
    private const string Entity = "expand_it_test";

    private static CdmEntitySchema TableSchema(int textColumns) => new()
    {
        EntityName = Entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "Amount", SqlType = "INT", IsNullable = true },
            .. Enumerable.Range(0, textColumns).Select(i => new CdmAttribute { Name = $"Text{i}", SqlType = "NVARCHAR(MAX)", IsNullable = true }),
        ],
    };

    // Columnas creadas con longitud fija (como una tabla de una versión antigua): todas las de texto
    // pasan a MAX, en cualquier caso de mayúsculas, y las demás no cambian.
    [SqlFact]
    public async Task Fixed_length_text_columns_become_max_and_the_rest_are_untouched()
    {
        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        await DropIfExistsAsync(conn);
        try
        {
            await ExecAsync(conn, $"CREATE TABLE [{Schema}].[{Entity}] ([Id] UNIQUEIDENTIFIER NOT NULL, [Amount] INT NULL, [TEXT0] NVARCHAR(100) NULL, [Text1] NVARCHAR(20) NULL, [Text2] NVARCHAR(MAX) NULL);");

            await new SqlMergeExecutor().EnsureTableAsync(conn, Schema, Entity, TableSchema(3), SqlServerVersion.SqlServer2022);

            Assert.Equal(-1, await LengthAsync(conn, "TEXT0"));
            Assert.Equal(-1, await LengthAsync(conn, "Text1"));
            Assert.Equal(-1, await LengthAsync(conn, "Text2"));
            Assert.Null(await LengthAsync(conn, "Amount"));
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    // Sobre una tabla ya al día, las idas al servidor de EnsureTableAsync no crecen con las columnas de
    // texto (antes, una consulta por columna NVARCHAR).
    [SqlFact]
    public async Task Checking_the_text_columns_takes_the_same_statements_whatever_their_number()
    {
        Assert.Equal(await EnsureStatementsAsync(textColumns: 1), await EnsureStatementsAsync(textColumns: 20));
    }

    private static async Task<long> EnsureStatementsAsync(int textColumns)
    {
        var merge = new SqlMergeExecutor();
        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        await DropIfExistsAsync(conn);
        try
        {
            await merge.EnsureTableAsync(conn, Schema, Entity, TableSchema(textColumns), SqlServerVersion.SqlServer2022);
            conn.StatisticsEnabled = true;
            conn.ResetStatistics();
            await merge.EnsureTableAsync(conn, Schema, Entity, TableSchema(textColumns), SqlServerVersion.SqlServer2022);
            var executions = (long)conn.RetrieveStatistics()["ServerRoundtrips"]!;
            conn.StatisticsEnabled = false;
            return executions;
        }
        finally
        {
            await DropIfExistsAsync(conn);
        }
    }

    private static async Task<int?> LengthAsync(SqlConnection conn, string column)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CHARACTER_MAXIMUM_LENGTH FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t AND COLUMN_NAME = @c";
        cmd.Parameters.AddWithValue("@s", Schema);
        cmd.Parameters.AddWithValue("@t", Entity);
        cmd.Parameters.AddWithValue("@c", column);
        return await cmd.ExecuteScalarAsync() is int len ? len : null;
    }

    private static Task DropIfExistsAsync(SqlConnection conn) =>
        ExecAsync(conn, $"IF OBJECT_ID('[{Schema}].[{Entity}]','U') IS NOT NULL DROP TABLE [{Schema}].[{Entity}];");

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
