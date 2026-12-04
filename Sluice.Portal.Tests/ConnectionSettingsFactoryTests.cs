using Microsoft.Data.SqlClient;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Connections;

namespace Sluice.Portal.Tests;

public class ConnectionSettingsFactoryTests
{
    [Fact]
    public void ResolveAdls_ReadsAllFieldsFromConnectionConfig()
    {
        var connection = new Connection
        {
            Id = "src",
            Name = "ADLS",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new Dictionary<string, string?>
            {
                ["account"] = "acct",
                ["container"] = "exports",
                ["parquet_container"] = "parquet-out",
                ["tenant_id"] = "tenant",
                ["client_id"] = "client",
                ["client_secret"] = "secret",
            },
        };

        var settings = ConnectionSettingsFactory.ResolveAdls(connection);
        Assert.Equal("acct", settings.Account);
        Assert.Equal("exports", settings.Container);
        Assert.Equal("parquet-out", settings.ParquetContainer);
    }

    [Fact]
    public void ResolveAdls_ThrowsWhenRequiredFieldMissing()
    {
        var connection = new Connection
        {
            Id = "src",
            Name = "ADLS",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new Dictionary<string, string?> { ["container"] = "exports" },
        };

        Assert.Throws<InvalidOperationException>(
            () => ConnectionSettingsFactory.ResolveAdls(connection));
    }

    [Fact]
    public void ResolveSql_BuildsConnectionStringFromParts()
    {
        var connection = new Connection
        {
            Id = "dst",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?>
            {
                ["host"] = "sql.local",
                ["database"] = "SalesDb",
                ["user"] = "loader",
                ["password"] = "p@ss",
            },
        };

        var settings = ConnectionSettingsFactory.ResolveSql(connection);
        // Se interpreta la cadena en vez de buscar texto: SqlConnectionStringBuilder la emite
        // con sus palabras clave canónicas ("Data Source", "Initial Catalog").
        var parsed = new SqlConnectionStringBuilder(settings.ConnectionString);
        Assert.Equal("sql.local", parsed.DataSource);
        Assert.Equal("SalesDb", parsed.InitialCatalog);
        Assert.Equal(SqlServerVersion.SqlServer2022, settings.Version);
    }

    // Sin la clave se valida el certificado del servidor: antes se confiaba en cualquiera, y un MITM
    // entre el portal y SQL capturaba el login aunque el canal fuera cifrado. Confiar es opt-in.
    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("no-es-bool", false)]
    [InlineData("true", true)]
    public void ResolveSql_trusts_the_server_certificate_only_when_asked(string? trust, bool expected)
    {
        var config = new Dictionary<string, string?> { ["host"] = "sql.local", ["database"] = "SalesDb", ["user"] = "loader", ["password"] = "p@ss" };
        if (trust is not null)
        {
            config["trust_server_certificate"] = trust;
        }

        var settings = ConnectionSettingsFactory.ResolveSql(new Connection
        {
            Id = "dst",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = config,
        });

        Assert.Equal(expected, new SqlConnectionStringBuilder(settings.ConnectionString).TrustServerCertificate);
    }

    // La cuenta se interpola en https://{cuenta}.dfs.core.windows.net: "atacante.com/" o "x#" mandaban
    // el token de Entra a otro host. Solo se aceptan nombres de cuenta y container válidos de Azure.
    [Theory]
    [InlineData("account", "atacante.com/")]
    [InlineData("account", "acct#")]
    [InlineData("account", "Acct")]
    [InlineData("container", "../synapse")]
    [InlineData("container", "a")]
    [InlineData("parquet_container", "pq/../x")]
    public void ResolveAdls_rejects_names_that_are_not_valid_azure_names(string key, string value)
    {
        var config = new Dictionary<string, string?>
        {
            ["account"] = "acct01",
            ["container"] = "synapse",
            ["tenant_id"] = "tenant",
            ["client_id"] = "client",
            ["client_secret"] = "secret",
            ["parquet_container"] = "parquet",
            [key] = value,
        };

        Assert.Throws<InvalidOperationException>(() => ConnectionSettingsFactory.ResolveAdls(new Connection
        {
            Id = "src",
            Name = "ADLS",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = config,
        }));
    }

    [Fact]
    public void ResolveSql_ReadsSqlVersionFromConfig()
    {
        var connection = new Connection
        {
            Id = "dst",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?>
            {
                ["host"] = "sql.local",
                ["database"] = "SalesDb",
                ["user"] = "loader",
                ["password"] = "p@ss",
                [SqlServerVersions.ConfigKey] = "2017",
            },
        };

        var settings = ConnectionSettingsFactory.ResolveSql(connection);
        Assert.Equal(SqlServerVersion.SqlServer2017, settings.Version);
    }

    // Sin valores por defecto de una base local: database y user son obligatorios, como host y password.
    [Theory]
    [InlineData("database", "SQL Server database is not configured.")]
    [InlineData("user", "SQL Server user is not configured.")]
    public void ResolveSql_requires_database_and_user(string missing, string message)
    {
        var config = new Dictionary<string, string?>
        {
            ["host"] = "sql.local",
            ["database"] = "SalesDb",
            ["user"] = "loader",
            ["password"] = "p@ss",
        };
        config.Remove(missing);

        var error = Assert.Throws<InvalidOperationException>(() => ConnectionSettingsFactory.ResolveSql(new Connection
        {
            Id = "dst",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = config,
        }));
        Assert.Equal(message, error.Message);
    }

    // La connection string se construía interpolando los valores: un ';' o '=' en la contraseña
    // (o en el host) añadía palabras clave nuevas a la cadena.
    [Fact]
    public void ResolveSql_keeps_special_characters_inside_their_own_values()
    {
        var settings = ConnectionSettingsFactory.ResolveSql(new Connection
        {
            Id = "conn-dst-test",
            Name = "Dst",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?>
            {
                ["host"] = "sql.example.local",
                ["database"] = "SalesDb",
                ["user"] = "loader",
                ["password"] = "Pa55;Database=master;Integrated Security=true",
            },
        });

        var parsed = new SqlConnectionStringBuilder(settings.ConnectionString);
        Assert.Equal("Pa55;Database=master;Integrated Security=true", parsed.Password);
        Assert.Equal("SalesDb", parsed.InitialCatalog);
        Assert.False(parsed.IntegratedSecurity);
        Assert.Equal("sql.example.local", parsed.DataSource);
        Assert.Equal("loader", parsed.UserID);
    }
}
