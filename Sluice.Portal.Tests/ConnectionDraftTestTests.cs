using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Probar un origen desde el formulario, sin guardarlo: el borrador llega a la factoría con los
// secretos que el formulario no reenvía (vacíos o enmascarados) tomados de la conexión guardada.
public sealed class ConnectionDraftTestTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-draft-" + Guid.NewGuid().ToString("N"));
    private readonly ConnectionStore _connections;
    private readonly RecordingFactory _factory = new();
    private readonly ConnectionService _service;

    public ConnectionDraftTestTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _connections = new ConnectionStore(options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        _connections.SaveNew(new Connection
        {
            Id = "conn-src-a",
            Name = "A",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new() { ["account"] = "acct", ["container"] = "synapse", ["client_secret"] = "saved-secret" },
        });
        _service = new ConnectionService(_connections, new PipelineStore(options), _factory, null!, new RecordingAuditLog(), new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options)), options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_masked_secret_is_taken_from_the_saved_source_and_nothing_is_saved()
    {
        var draft = Draft(account: "acct", secret: SecretMasker.MaskValue) with
        {
            Config = new() { ["account"] = "acct", ["container"] = "synapse2", ["client_secret"] = SecretMasker.MaskValue },
        };

        var result = await _service.TestSourceDraftAsync(AuditActor.Ui(), draft, "conn-src-a");

        Assert.True(result.Ok);
        var tested = Assert.Single(_factory.Tested);
        Assert.Equal("synapse2", tested.Config["container"]);
        Assert.NotEqual(SecretMasker.MaskValue, tested.Config["client_secret"]);
        Assert.False(string.IsNullOrEmpty(tested.Config["client_secret"]));
        Assert.Equal("synapse", _connections.GetById("conn-src-a")!.Config["container"]);
    }

    // Probar sin guardar con otra cuenta y el secreto en blanco mandaba el secreto guardado (y el
    // token de Entra que se obtiene con él) a la cuenta nueva: quien editara el origen se lo llevaba.
    [Fact]
    public async Task The_saved_secret_is_not_sent_to_another_account()
    {
        await _service.TestSourceDraftAsync(AuditActor.Ui(), Draft(account: "acct2", secret: SecretMasker.MaskValue), "conn-src-a");

        var tested = Assert.Single(_factory.Tested);
        Assert.Equal("acct2", tested.Config["account"]);
        Assert.False(tested.Config.TryGetValue("client_secret", out var secret) && !string.IsNullOrEmpty(secret) && secret != SecretMasker.MaskValue);
    }

    // Lo mismo al guardar: cambiar el host de un destino exige volver a escribir la contraseña.
    [Fact]
    public async Task Changing_the_host_without_retyping_the_password_is_rejected()
    {
        _connections.SaveNew(new Connection
        {
            Id = "conn-dst-a",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new() { ["host"] = "sql.local", ["database"] = "SalesDb", ["user"] = "loader", ["password"] = "saved-password" },
        });
        var moved = new Connection
        {
            Id = "conn-dst-a",
            Name = "SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new() { ["host"] = "otro.example", ["database"] = "SalesDb", ["user"] = "loader", ["password"] = SecretMasker.MaskValue },
        };

        var storedPassword = _connections.GetById("conn-dst-a")!.Config["password"];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.UpdateAsync(AuditActor.Ui(), "conn-dst-a", moved));

        Assert.Contains("host", error.Message);
        Assert.Equal("sql.local", _connections.GetById("conn-dst-a")!.Config["host"]);

        // Con la misma máquina el guardado se conserva; con la contraseña escrita también se acepta.
        await _service.UpdateAsync(AuditActor.Ui(), "conn-dst-a", moved with { Config = new(moved.Config) { ["host"] = "sql.local", ["database"] = "OtraDb" } });
        Assert.Equal(storedPassword, _connections.GetById("conn-dst-a")!.Config["password"]);
        await _service.UpdateAsync(AuditActor.Ui(), "conn-dst-a", moved with { Config = new(moved.Config) { ["password"] = "nueva" } });
        Assert.Equal("otro.example", _connections.GetById("conn-dst-a")!.Config["host"]);
    }

    // Un origen nuevo se prueba tal cual; un fallo devuelve el mensaje y su código conocido.
    [Fact]
    public async Task A_new_source_is_tested_as_typed_and_failures_carry_the_message()
    {
        _factory.Fail = "ADLS storage account is not configured.";

        var result = await _service.TestSourceDraftAsync(AuditActor.Ui(), Draft(account: "", secret: "typed"), existingId: null);

        Assert.False(result.Ok);
        Assert.Equal("ADLS storage account is not configured.", result.Message);
        Assert.Equal("typed", Assert.Single(_factory.Tested).Config["client_secret"]);
    }

    private static Connection Draft(string account, string secret) => new()
    {
        Id = "conn-src-draft",
        Name = "Draft",
        Role = ConnectionRole.Source,
        Type = "adls",
        Config = new() { ["account"] = account, ["container"] = "synapse", ["client_secret"] = secret },
    };

    private sealed class RecordingFactory : IAdlsClientFactory
    {
        public List<Connection> Tested { get; } = [];
        public string? Fail { get; set; }

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(Connection connection, CancellationToken cancellationToken = default)
        {
            Tested.Add(connection);
            return Task.FromResult(Fail is null ? (true, "ADLS reachable.") : (false, Fail));
        }
    }
}
