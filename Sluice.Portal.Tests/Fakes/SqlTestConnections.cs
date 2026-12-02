using Microsoft.Data.SqlClient;

namespace Sluice.Portal.Tests.Fakes;

// La conexión de destino ya no admite connection_string: los tests con SQL real pasan la de
// SLUICE_TEST_SQL a los campos del formulario.
internal static class SqlTestConnections
{
    public static Dictionary<string, string?> Fields(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        return new Dictionary<string, string?>
        {
            ["host"] = builder.DataSource,
            ["database"] = builder.InitialCatalog,
            ["user"] = builder.UserID,
            ["password"] = builder.Password,
            ["trust_server_certificate"] = builder.TrustServerCertificate ? "true" : "false",
        };
    }
}
