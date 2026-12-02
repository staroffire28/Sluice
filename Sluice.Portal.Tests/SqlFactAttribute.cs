namespace Sluice.Portal.Tests;

// Tests que necesitan un SQL Server real (connection string en SLUICE_TEST_SQL).
// En local, sin la variable, salen como Skipped: antes hacían "return" y salían como Passed sin
// ejecutar nada. En CI (CI=true, lo define GitHub Actions) nunca se saltan: si falta la variable
// fallan, para que el MERGE no vuelva a quedar sin cobertura en silencio. Lo mismo en local con
// SLUICE_REQUIRE_SQL=1 (lo define run-all-tests.ps1 antes del push).
public sealed class SqlFactAttribute : FactAttribute
{
    public const string Variable = "SLUICE_TEST_SQL";

    public SqlFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(ConnectionString) && !IsRequired)
        {
            Skip = $"Requiere SQL Server: define {Variable} con una connection string.";
        }
    }

    private static string? ConnectionString => Environment.GetEnvironmentVariable(Variable);

    private static bool IsRequired =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase)
        || Environment.GetEnvironmentVariable("SLUICE_REQUIRE_SQL") == "1";

    public static string RequireConnectionString() =>
        string.IsNullOrWhiteSpace(ConnectionString)
            ? throw new InvalidOperationException($"{Variable} no está definida y el entorno exige SQL (CI o SLUICE_REQUIRE_SQL=1): estos tests deben ejecutarse.")
            : ConnectionString;
}
