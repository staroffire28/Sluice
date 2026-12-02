using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// S3: la cadena de conexión SQL libre (connection_string) permitía apuntar a cualquier servidor con
// cualquier autenticación (p. ej. Authentication=Active Directory Default, que manda un token de Entra).
// Se quita: una migración única la pasa a campos cuando solo lleva claves inocuas.
public sealed class ConnectionStringRemovalTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-cs-removal-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly ConnectionSecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly ConnectionStore _store;
    private readonly ConnectionResolver _resolver;
    private readonly RecordingAuditLog _audit = new();

    public ConnectionStringRemovalTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _store = new ConnectionStore(_options, _protector);
        _resolver = new ConnectionResolver(_store, _protector);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private void SaveWithConnectionString(string id, string connectionString) =>
        _store.SaveNew(new Connection
        {
            Id = id,
            Name = id,
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?> { ["connection_string"] = connectionString, ["sql_version"] = "2019" },
        });

    private void Migrate() => ConnectionMigrations.RemoveSqlConnectionStrings(_store, _resolver, _audit, _dataDir);

    [Fact]
    public void A_simple_connection_string_becomes_fields_and_is_removed()
    {
        SaveWithConnectionString("dst-simple",
            "Server=sql1,1433;Database=Sales;User ID=etl;Password='p;a=ss';TrustServerCertificate=True;Encrypt=True;Command Timeout=60;Application Name=x");

        Migrate();

        var config = _resolver.GetUnmasked("dst-simple")!.Config;
        Assert.False(config.ContainsKey("connection_string"));
        Assert.Equal("sql1,1433", config["host"]);
        Assert.Equal("Sales", config["database"]);
        Assert.Equal("etl", config["user"]);
        Assert.Equal("p;a=ss", config["password"]);
        Assert.Equal("true", config["trust_server_certificate"]);
        Assert.Equal("2019", config["sql_version"]);
        Assert.False(config.ContainsKey(ConnectionMigrations.FieldsRequiredKey));

        // En disco: la contraseña cifrada y ni rastro de la cadena.
        var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dataDir, "connections", "dst-simple.json")));
        var onDisk = json.RootElement.GetProperty("config");
        Assert.StartsWith("enc:v1:", onDisk.GetProperty("password").GetString());
        Assert.False(onDisk.TryGetProperty("connection_string", out _));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditActor.Migration, AuditOutcome.Ok, "dst-simple"), (entry.Actor, entry.Outcome, entry.Target));
    }

    // Los campos siempre cifran: la confianza en el certificado se deduce para que siga conectando igual.
    [Theory]
    [InlineData("Server=sql1;Database=Sales;User ID=etl;Password=p;Encrypt=False", "true")]
    [InlineData("Server=sql1;Database=Sales;User ID=etl;Password=p", "false")]
    [InlineData("Server=sql1;Database=Sales;User ID=etl;Password=p;Encrypt=False;TrustServerCertificate=False", "false")]
    public void The_certificate_trust_keeps_how_the_string_connected(string connectionString, string expected)
    {
        SaveWithConnectionString("dst-trust-derived", connectionString);

        Migrate();

        Assert.Equal(expected, _resolver.GetUnmasked("dst-trust-derived")!.Config["trust_server_certificate"]);
    }

    [Fact]
    public void A_connection_string_with_other_keys_is_marked_kept_and_its_pipeline_is_refused()
    {
        SaveWithConnectionString("dst-entra", "Server=sql1;Database=Sales;Authentication=Active Directory Default");

        Migrate();

        var connection = _store.GetById("dst-entra")!;
        Assert.False(connection.Config.ContainsKey("connection_string"));
        Assert.Contains("Authentication", connection.Config[ConnectionMigrations.FieldsRequiredKey]);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditActor.Migration, AuditOutcome.Rejected, "dst-entra"), (entry.Actor, entry.Outcome, entry.Target));
        Assert.Contains("Authentication", entry.Message);

        var refused = Assert.Throws<ConnectionFieldsRequiredException>(() => ConnectionFieldsRequiredException.ThrowIfMarked(connection));
        Assert.Equal("dst-entra", refused.ConnectionName);
    }

    [Fact]
    public void The_migration_runs_only_once()
    {
        Migrate();
        SaveWithConnectionString("dst-late", "Server=sql1;Database=Sales;User ID=etl;Password=p");

        Migrate();

        Assert.Equal("Server=sql1;Database=Sales;User ID=etl;Password=p", _resolver.GetUnmasked("dst-late")!.Config["connection_string"]);
        Assert.Empty(_audit.Entries);
    }

    [Fact]
    public void The_resolver_no_longer_reads_the_connection_string()
    {
        var connection = new Connection
        {
            Id = "dst-raw",
            Name = "dst-raw",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?> { ["connection_string"] = "Server=sql1;Database=Sales;User ID=etl;Password=p" },
        };

        Assert.Throws<InvalidOperationException>(() => ConnectionSettingsFactory.ResolveSql(connection));
    }

    [Fact]
    public async Task Turning_on_trust_server_certificate_requires_the_password_again()
    {
        _store.SaveNew(new Connection
        {
            Id = "dst-trust",
            Name = "dst-trust",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?>
            {
                ["host"] = "sql1", ["database"] = "Sales", ["user"] = "etl", ["password"] = "p", ["trust_server_certificate"] = "false",
            },
        });
        var service = new ConnectionService(_store, new PipelineStore(_options), null!, null!, _audit,
            new JobService(new JobStore(_options)), new TaskStore(_options, new SettingsStore(_options)), _options);
        Connection Trusting(string? password) => service.Get("dst-trust")! with
        {
            Config = new Dictionary<string, string?>
            {
                ["host"] = "sql1", ["database"] = "Sales", ["user"] = "etl", ["password"] = password, ["trust_server_certificate"] = "true",
            },
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UpdateAsync(AuditActor.Ui(), "dst-trust", Trusting("")));
        Assert.Equal("false", _store.GetById("dst-trust")!.Config["trust_server_certificate"]);

        await service.UpdateAsync(AuditActor.Ui(), "dst-trust", Trusting("p2"));
        Assert.Equal(("true", "p2"), (_resolver.GetUnmasked("dst-trust")!.Config["trust_server_certificate"], _resolver.GetUnmasked("dst-trust")!.Config["password"]));
    }
}

// Por la API: no se acepta connection_string, y un pipeline con un destino marcado no arranca.
public sealed class ConnectionStringRemovalApiTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public ConnectionStringRemovalApiTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedClient();
    }

    private static Connection Destination(string id, Dictionary<string, string?> config) => new()
    {
        Id = id, Name = id, Role = ConnectionRole.Destination, Type = "sqlserver", Config = config,
    };

    [Fact]
    public async Task Post_and_put_with_a_connection_string_return_400()
    {
        var withString = new Dictionary<string, string?> { ["connection_string"] = "Server=evil;Database=x;User ID=u;Password=p" };
        var created = await _client.PostAsJsonAsync("/api/connections", Destination("dst-api-cs", withString));
        Assert.Equal(HttpStatusCode.BadRequest, created.StatusCode);

        var fields = new Dictionary<string, string?> { ["host"] = "sql", ["database"] = "db", ["user"] = "u", ["password"] = "p" };
        (await _client.PostAsJsonAsync("/api/connections", Destination("dst-api-ok", fields))).EnsureSuccessStatusCode();
        var updated = await _client.PutAsJsonAsync("/api/connections/dst-api-ok", Destination("dst-api-ok", new(fields) { ["connection_string"] = "Server=evil" }));
        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);
        Assert.False(_factory.Services.GetRequiredService<ConnectionStore>().GetById("dst-api-ok")!.Config.ContainsKey("connection_string"));
    }

    [Fact]
    public async Task Running_a_pipeline_whose_destination_needs_its_fields_returns_400_with_the_reason()
    {
        var connections = _factory.Services.GetRequiredService<ConnectionStore>();
        connections.SaveNew(Destination("dst-api-marked", new() { [ConnectionMigrations.FieldsRequiredKey] = "Authentication" }));
        connections.SaveNew(new Connection
        {
            Id = "src-api-marked", Name = "src-api-marked", Role = ConnectionRole.Source, Type = "adls",
            Config = new Dictionary<string, string?> { ["account"] = "acct", ["container"] = "dataverse" },
        });
        _factory.Services.GetRequiredService<PipelineStore>().Save(new PipelineModel
        {
            Id = "pipe-api-marked", Name = "Marked", SourceId = "src-api-marked", DestinationId = "dst-api-marked",
        });

        var run = await _client.PostAsync("/api/pipelines/pipe-api-marked/run", null);

        Assert.Equal(HttpStatusCode.BadRequest, run.StatusCode);
        Assert.Contains("dst-api-marked", await run.Content.ReadAsStringAsync());
        Assert.Empty(_factory.Services.GetRequiredService<IJobService>().ListRunning().Where(j => j.PipelineId == "pipe-api-marked"));
    }
}
