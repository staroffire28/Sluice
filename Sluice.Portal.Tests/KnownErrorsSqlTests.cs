using Microsoft.Data.SqlClient;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// SqlException no tiene constructor público: la clasificación por número se prueba con errores
// reales de SQL Server (ver SqlFactAttribute).
public sealed class KnownErrorsSqlTests
{
    private static string ConnStr => SqlFactAttribute.RequireConnectionString();

    [SqlFact]
    public async Task A_truncated_value_is_classified_by_its_error_number()
    {
        await using var conn = new SqlConnection(ConnStr);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE #t (c NVARCHAR(5)); INSERT INTO #t VALUES (N'demasiado largo');";

        var ex = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());

        Assert.Equal(KnownErrors.SqlTruncated, KnownErrors.CodeFrom(ex));
    }

    [SqlFact]
    public async Task A_wrong_password_and_a_missing_database_are_classified()
    {
        var wrongPassword = new SqlConnectionStringBuilder(ConnStr) { Password = "no-es-la-clave-1!", ConnectTimeout = 10 };
        var login = await Assert.ThrowsAsync<SqlException>(() => OpenAsync(wrongPassword.ConnectionString));
        Assert.Equal(KnownErrors.SqlLogin, KnownErrors.CodeFrom(login));

        var missingDatabase = new SqlConnectionStringBuilder(ConnStr) { InitialCatalog = "NoExiste_" + Guid.NewGuid().ToString("N")[..8], ConnectTimeout = 10 };
        var database = await Assert.ThrowsAsync<SqlException>(() => OpenAsync(missingDatabase.ConnectionString));
        Assert.Equal(KnownErrors.SqlDatabase, KnownErrors.CodeFrom(database));
    }

    private static async Task OpenAsync(string connectionString)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
    }
}
