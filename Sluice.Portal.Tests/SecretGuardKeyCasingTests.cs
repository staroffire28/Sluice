using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// S1 (revisión del 12-nov): la guarda "el secreto guardado no viaja a otro destino" buscaba las claves
// en minúsculas sobre el Config que llega del cuerpo de la API (un Dictionary ordinal), y la fusión
// posterior no distingue mayúsculas. Un PUT con "Host" pisaba el host guardado conservando la
// contraseña cifrada: la siguiente prueba o el siguiente job la enviaban al servidor nuevo.
public sealed class SecretGuardKeyCasingTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-keycasing-" + Guid.NewGuid().ToString("N"));
    private readonly ConnectionStore _connections;
    private readonly ConnectionResolver _resolver;
    private readonly RecordingFactory _factory = new();
    private readonly RecordingSqlFactory _sql = new();
    private readonly ConnectionService _service;

    public SecretGuardKeyCasingTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var protector = new ConnectionSecretProtector(new EphemeralDataProtectionProvider());
        _connections = new ConnectionStore(options, protector);
        _resolver = new ConnectionResolver(_connections, protector);
        _connections.SaveNew(new Connection
        {
            Id = "conn-dst",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new()
            {
                ["host"] = "sql.local", ["database"] = "SalesDb", ["user"] = "loader", ["password"] = "saved-password",
                ["trust_server_certificate"] = "false",
            },
        });
        _connections.SaveNew(new Connection
        {
            Id = "conn-src",
            Name = "ADLS",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new()
            {
                ["account"] = "acct", ["container"] = "synapse", ["tenant_id"] = "tenant", ["client_id"] = "app",
                ["client_secret"] = "saved-secret",
            },
        });
        _service = new ConnectionService(_connections, new PipelineStore(options), _factory, _sql, new RecordingAuditLog(),
            new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options)), options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Lo que envía el formulario (o la API) al editar el destino sin volver a escribir la contraseña.
    private static Connection Destination(Dictionary<string, string?> changes)
    {
        var config = new Dictionary<string, string?>
        {
            ["database"] = "SalesDb", ["user"] = "loader", ["password"] = SecretMasker.MaskValue,
        };
        foreach (var (key, value) in changes)
        {
            config[key] = value;
        }

        return new Connection { Id = "conn-dst", Name = "SQL", Role = ConnectionRole.Destination, Type = "sqlserver", Config = config };
    }

    private static Connection Source(Dictionary<string, string?> changes)
    {
        var config = new Dictionary<string, string?>
        {
            ["container"] = "synapse", ["client_id"] = "app", ["client_secret"] = SecretMasker.MaskValue,
        };
        foreach (var (key, value) in changes)
        {
            config[key] = value;
        }

        return new Connection { Id = "conn-src", Name = "ADLS", Role = ConnectionRole.Source, Type = "adls", Config = config };
    }

    private void AssertDestinationUnchanged()
    {
        var saved = _resolver.GetUnmasked("conn-dst")!.Config;
        Assert.Equal("sql.local", saved.GetValueOrDefault("host"));
        Assert.Null(saved.GetValueOrDefault("server"));
        Assert.Equal("false", saved.GetValueOrDefault("trust_server_certificate"));
        Assert.Equal("saved-password", saved.GetValueOrDefault("password"));
    }

    [Theory]
    [InlineData("Host")]
    [InlineData("HOST")]
    [InlineData("SERVER")]
    [InlineData("Server")]
    public async Task Changing_the_host_with_other_casing_without_the_password_is_rejected(string key)
    {
        var moved = Destination(new() { ["host"] = null, [key] = "otro.example" });
        moved.Config.Remove("host");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(AuditActor.Ui(), "conn-dst", moved));

        Assert.Contains("host", error.Message);
        AssertDestinationUnchanged();
    }

    [Theory]
    [InlineData("TRUST_SERVER_CERTIFICATE")]
    [InlineData("Trust_Server_Certificate")]
    public async Task Turning_on_trust_with_other_casing_without_the_password_is_rejected(string key)
    {
        var trusting = Destination(new() { ["host"] = "sql.local", [key] = "true" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(AuditActor.Ui(), "conn-dst", trusting));

        Assert.Contains("trust_server_certificate", error.Message);
        AssertDestinationUnchanged();
    }

    [Theory]
    [InlineData("Tenant_Id", "otro-tenant")]
    [InlineData("TENANT_ID", "otro-tenant")]
    [InlineData("Account", "acct2")]
    [InlineData("Storage_Account", "acct2")]
    public async Task Changing_the_source_target_with_other_casing_without_the_secret_is_rejected(string key, string value)
    {
        var moved = Source(new() { ["account"] = "acct", ["tenant_id"] = "tenant" });
        moved.Config.Remove(key.Contains("tenant", StringComparison.OrdinalIgnoreCase) ? "tenant_id" : "account");
        moved.Config[key] = value;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(AuditActor.Ui(), "conn-src", moved));

        var saved = _resolver.GetUnmasked("conn-src")!.Config;
        Assert.Equal(("acct", "tenant", "saved-secret"), (saved.GetValueOrDefault("account"), saved.GetValueOrDefault("tenant_id"), saved.GetValueOrDefault("client_secret")));
        Assert.Null(saved.GetValueOrDefault("storage_account"));
    }

    // Probar sin guardar: el secreto guardado tampoco viaja a la cuenta escrita con otras mayúsculas.
    [Theory]
    [InlineData("Account")]
    [InlineData("Tenant_Id")]
    public async Task Testing_a_draft_with_other_casing_does_not_send_the_saved_secret(string key)
    {
        var draft = Source(new() { ["account"] = "acct", ["tenant_id"] = "tenant" });
        draft.Config.Remove(key.ToLowerInvariant());
        draft.Config[key] = "otro";

        await _service.TestSourceDraftAsync(AuditActor.Ui(), draft, "conn-src");

        var tested = Assert.Single(_factory.Tested);
        Assert.Equal("otro", tested.Config.GetValueOrDefault(key.ToLowerInvariant()));
        Assert.False(tested.Config.TryGetValue("client_secret", out var secret) && !string.IsNullOrEmpty(secret) && secret != SecretMasker.MaskValue);
    }

    // Probar un destino sin guardar (detectar la versión): la contraseña guardada no viaja al host
    // escrito con otras mayúsculas.
    [Theory]
    [InlineData("Host")]
    [InlineData("SERVER")]
    public async Task Testing_a_destination_draft_with_other_casing_does_not_send_the_saved_password(string key)
    {
        var draft = Destination(new() { [key] = "otro.example" });

        await _service.DetectSqlVersionAsync(AuditActor.Ui(), draft, "conn-dst");

        var tested = Assert.Single(_sql.Tested);
        var password = tested.Config.GetValueOrDefault("password");
        Assert.True(string.IsNullOrEmpty(password) || password == SecretMasker.MaskValue, $"Se envió la contraseña guardada: {password}");
    }

    // Dos claves que solo difieren en mayúsculas no se resuelven en silencio: se rechazan, también al
    // crear y al probar un borrador.
    [Fact]
    public async Task The_same_key_twice_with_different_casing_is_rejected()
    {
        var both = Destination(new() { ["host"] = "sql.local", ["Host"] = "otro.example" });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(AuditActor.Ui(), "conn-dst", both));
        Assert.Contains("host", error.Message, StringComparison.OrdinalIgnoreCase);
        AssertDestinationUnchanged();

        Assert.Throws<InvalidOperationException>(() => _service.Create(AuditActor.Ui(), both with
        {
            Id = "conn-dst-new",
            Config = new() { ["host"] = "a", ["HOST"] = "b", ["database"] = "db", ["user"] = "u", ["password"] = "p" },
        }));
        Assert.Null(_connections.GetById("conn-dst-new"));

        var draft = Source(new() { ["account"] = "acct", ["ACCOUNT"] = "otro", ["tenant_id"] = "tenant" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.TestSourceDraftAsync(AuditActor.Ui(), draft, "conn-src"));
        Assert.Empty(_factory.Tested);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.DetectSqlVersionAsync(AuditActor.Ui(), both, "conn-dst"));
        Assert.Empty(_sql.Tested);
    }

    // Lo de siempre sigue igual: con las claves en minúsculas y el mismo destino, el secreto se conserva.
    [Fact]
    public async Task Editing_with_lowercase_keys_keeps_working()
    {
        await _service.UpdateAsync(AuditActor.Ui(), "conn-dst", Destination(new() { ["host"] = "sql.local", ["database"] = "OtraDb" }));

        var saved = _resolver.GetUnmasked("conn-dst")!.Config;
        Assert.Equal(("sql.local", "OtraDb", "saved-password"), (saved["host"], saved["database"], saved["password"]));

        await _service.UpdateAsync(AuditActor.Ui(), "conn-dst", Destination(new() { ["host"] = "otro.example", ["password"] = "nueva" }));
        saved = _resolver.GetUnmasked("conn-dst")!.Config;
        Assert.Equal(("otro.example", "nueva"), (saved["host"], saved["password"]));
    }

    // Una clave con otras mayúsculas y el mismo valor no es un cambio de destino: se acepta y queda
    // una sola clave.
    [Fact]
    public async Task The_same_host_with_other_casing_keeps_the_secret_and_a_single_key()
    {
        var same = Destination(new() { ["Host"] = "sql.local", ["database"] = "OtraDb" });

        await _service.UpdateAsync(AuditActor.Ui(), "conn-dst", same);

        var saved = _resolver.GetUnmasked("conn-dst")!.Config;
        Assert.Equal(("sql.local", "OtraDb", "saved-password"), (saved["host"], saved["database"], saved["password"]));
        Assert.Single(saved.Keys, key => string.Equals(key, "host", StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RecordingFactory : IAdlsClientFactory
    {
        public List<Connection> Tested { get; } = [];

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(Connection connection, CancellationToken cancellationToken = default)
        {
            Tested.Add(connection);
            return Task.FromResult((true, "ADLS reachable."));
        }
    }

    private sealed class RecordingSqlFactory : ISqlConnectionFactory
    {
        public List<Connection> Tested { get; } = [];

        public Task<SqlConnection> OpenAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GetSchema(string connectionId) => throw new NotSupportedException();

        public SqlServerVersion GetSqlVersion(string connectionId) => throw new NotSupportedException();

        public Task<int> DetectMajorVersionAsync(Connection connection, CancellationToken cancellationToken = default)
        {
            Tested.Add(connection);
            return Task.FromResult(16);
        }
    }
}
