using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// El certificado del servidor SQL pasa a validarse por defecto. Las conexiones que ya existían no
// tenían la opción (el formulario no la ofrecía) y confiaban en cualquiera: una única vez se deja
// "confiar" explícito en ellas para que sigan funcionando igual (p. ej. un SQL con certificado
// autofirmado); las que se creen después validan el certificado salvo que se marque la casilla.
public sealed class ConnectionMigrationsTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-connmig-" + Guid.NewGuid().ToString("N"));
    private readonly ConnectionStore _store;

    public ConnectionMigrationsTests()
    {
        Directory.CreateDirectory(_dataDir);
        _store = new ConnectionStore(Options.Create(new AppOptions { DataDir = _dataDir }),
            new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Existing_sql_connections_keep_trusting_the_certificate_and_it_runs_only_once()
    {
        _store.SaveNew(Sql("conn-dst-old", trust: null));
        _store.SaveNew(Sql("conn-dst-strict", trust: "false"));
        _store.SaveNew(new Connection { Id = "conn-src-a", Name = "A", Role = ConnectionRole.Source, Type = "adls", Config = new() { ["account"] = "acct01" } });
        var storedPassword = _store.GetById("conn-dst-old")!.Config["password"];

        ConnectionMigrations.PinTrustServerCertificate(_store, _dataDir);

        Assert.Equal("true", _store.GetById("conn-dst-old")!.Config["trust_server_certificate"]);
        Assert.Equal("false", _store.GetById("conn-dst-strict")!.Config["trust_server_certificate"]);
        Assert.False(_store.GetById("conn-src-a")!.Config.ContainsKey("trust_server_certificate"));
        Assert.Equal(storedPassword, _store.GetById("conn-dst-old")!.Config["password"]); // el secreto (cifrado) no cambia

        // Una conexión creada después (p. ej. por la API sin la clave) ya no se toca.
        _store.SaveNew(Sql("conn-dst-new", trust: null));
        ConnectionMigrations.PinTrustServerCertificate(_store, _dataDir);

        Assert.False(_store.GetById("conn-dst-new")!.Config.ContainsKey("trust_server_certificate"));
    }

    private static Connection Sql(string id, string? trust)
    {
        var config = new Dictionary<string, string?> { ["host"] = "sql.local", ["database"] = "SalesDb", ["user"] = "loader", ["password"] = "password" };
        if (trust is not null)
        {
            config["trust_server_certificate"] = trust;
        }

        return new Connection { Id = id, Name = id, Role = ConnectionRole.Destination, Type = "sqlserver", Config = config };
    }
}
