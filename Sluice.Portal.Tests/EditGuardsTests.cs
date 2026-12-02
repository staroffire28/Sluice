using System.Net;
using System.Net.Http.Json;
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

// D2: cambiar a dónde lee o escribe un pipeline (su origen o destino, o el host, la cuenta o el
// almacenamiento de una conexión) con un job en curso partía el job entre el sitio viejo y el nuevo.
public sealed class EditGuardsTests : IDisposable
{
    private const string PipelineId = "pipe-guard";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-edit-guards-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly ConnectionStore _connectionStore;
    private readonly PipelineStore _pipelineStore;
    private readonly JobService _jobs;
    private readonly TaskStore _tasks;
    private readonly PipelineService _pipelines;
    private readonly ConnectionService _connections;

    public EditGuardsTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _connectionStore = new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        _pipelineStore = new PipelineStore(_options);
        _jobs = new JobService(new JobStore(_options));
        _tasks = new TaskStore(_options, new SettingsStore(_options));
        _pipelines = TestPipelines.Create(_options, _pipelineStore, _connectionStore, jobs: _jobs, tasks: _tasks);
        _connections = new ConnectionService(_connectionStore, _pipelineStore, null!, null!, new RecordingAuditLog(), _jobs, _tasks, _options);

        _connectionStore.SaveNew(Source("src-a"));
        _connectionStore.SaveNew(Destination("dst-a"));
        _connectionStore.SaveNew(Destination("dst-b"));
        _pipelineStore.Save(new PipelineModel { Id = PipelineId, Name = "Guard", SourceId = "src-a", DestinationId = "dst-a" });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private void StartJob() =>
        _jobs.Create(new Job { Id = "job-running", PipelineId = PipelineId, Status = JobStatus.Running });

    [Fact]
    public async Task Changing_the_destination_of_a_busy_pipeline_is_refused_and_keeps_it()
    {
        StartJob();

        await Assert.ThrowsAsync<PipelineBusyException>(() =>
            _pipelines.UpdateAsync(AuditActor.Ui(), PipelineId, _pipelines.Get(PipelineId)! with { DestinationId = "dst-b" }));

        Assert.Equal("dst-a", _pipelineStore.GetById(PipelineId)!.DestinationId);
    }

    // D5: las tres etapas leen DeleteMode al empezar la suya; cambiarlo con un job en curso hacía que
    // un mismo job ingiriera con un modo y cargara con otro.
    [Fact]
    public async Task Changing_the_delete_mode_of_a_busy_pipeline_is_refused_and_keeps_it()
    {
        StartJob();

        await Assert.ThrowsAsync<PipelineBusyException>(() =>
            _pipelines.UpdateAsync(AuditActor.Ui(), PipelineId, _pipelines.Get(PipelineId)! with { DeleteMode = DeleteMode.Ignore }));

        Assert.Equal(DeleteMode.Delete, _pipelineStore.GetById(PipelineId)!.DeleteMode);
    }

    [Fact]
    public async Task Renaming_a_busy_pipeline_is_allowed()
    {
        StartJob();

        var updated = await _pipelines.UpdateAsync(AuditActor.Ui(), PipelineId, _pipelines.Get(PipelineId)! with { Name = "Guard 2" });

        Assert.Equal("Guard 2", updated!.Name);
    }

    [Fact]
    public async Task Changing_the_host_of_a_destination_in_use_by_a_busy_pipeline_is_refused()
    {
        StartJob();
        var edited = _connections.Get("dst-a")! with
        {
            Config = new Dictionary<string, string?> { ["host"] = "sql-new", ["database"] = "db", ["user"] = "sa", ["password"] = "s3cret" },
        };

        await Assert.ThrowsAsync<PipelineBusyException>(() => _connections.UpdateAsync(AuditActor.Ui(), "dst-a", edited));

        Assert.Equal("sql-old", _connectionStore.GetById("dst-a")!.Config["host"]);
    }

    [Fact]
    public async Task Changing_the_account_of_a_source_in_use_by_a_busy_pipeline_is_refused()
    {
        StartJob();
        var edited = _connections.Get("src-a")! with
        {
            Config = new Dictionary<string, string?>(_connections.Get("src-a")!.Config) { ["account"] = "otheraccount", ["client_secret"] = "s3cret" },
        };

        await Assert.ThrowsAsync<PipelineBusyException>(() => _connections.UpdateAsync(AuditActor.Ui(), "src-a", edited));

        Assert.Equal("oldaccount", _connectionStore.GetById("src-a")!.Config["account"]);
    }

    [Fact]
    public async Task Changing_the_parquet_container_of_a_source_in_use_by_a_busy_pipeline_is_refused()
    {
        StartJob();
        var edited = _connections.Get("src-a")! with
        {
            Config = new Dictionary<string, string?>(_connections.Get("src-a")!.Config) { ["parquet_container"] = "parquet-new" },
        };

        await Assert.ThrowsAsync<PipelineBusyException>(() => _connections.UpdateAsync(AuditActor.Ui(), "src-a", edited));

        Assert.Equal("parquet-old", _connectionStore.GetById("src-a")!.Config["parquet_container"]);
    }

    [Fact]
    public async Task Changing_the_database_of_a_destination_in_use_by_a_busy_pipeline_is_refused()
    {
        StartJob();
        var edited = _connections.Get("dst-a")! with
        {
            Config = new Dictionary<string, string?> { ["host"] = "sql-old", ["database"] = "other-db", ["user"] = "sa", ["password"] = "" },
        };

        await Assert.ThrowsAsync<PipelineBusyException>(() => _connections.UpdateAsync(AuditActor.Ui(), "dst-a", edited));

        Assert.Equal("db", _connectionStore.GetById("dst-a")!.Config["database"]);
    }

    [Fact]
    public async Task Changing_the_lake_container_of_a_source_in_use_by_a_busy_pipeline_is_refused()
    {
        StartJob();
        var edited = _connections.Get("src-a")! with
        {
            Config = new Dictionary<string, string?>(_connections.Get("src-a")!.Config) { ["container"] = "other-lake" },
        };

        await Assert.ThrowsAsync<PipelineBusyException>(() => _connections.UpdateAsync(AuditActor.Ui(), "src-a", edited));
    }

    [Fact]
    public async Task An_empty_value_for_a_missing_key_is_not_a_retarget()
    {
        StartJob();
        var edited = _connections.Get("src-a")! with
        {
            Name = "Renamed",
            Config = new Dictionary<string, string?>(_connections.Get("src-a")!.Config) { ["database"] = "" },
        };

        var (updated, _) = await _connections.UpdateAsync(AuditActor.Ui(), "src-a", edited);

        Assert.Equal("Renamed", updated!.Name);
    }

    [Fact]
    public async Task Renaming_a_connection_in_use_by_a_busy_pipeline_is_allowed()
    {
        StartJob();

        var (updated, _) = await _connections.UpdateAsync(AuditActor.Ui(), "dst-a", _connections.Get("dst-a")! with { Name = "Renamed" });

        Assert.Equal("Renamed", updated!.Name);
    }

    [Fact]
    public async Task Changing_the_host_of_a_destination_no_busy_pipeline_uses_is_allowed()
    {
        StartJob();
        var edited = _connections.Get("dst-b")! with
        {
            Config = new Dictionary<string, string?> { ["host"] = "sql-new", ["database"] = "db", ["user"] = "sa", ["password"] = "s3cret" },
        };

        var (updated, _) = await _connections.UpdateAsync(AuditActor.Ui(), "dst-b", edited);

        Assert.Equal("sql-new", updated!.Config["host"]);
    }

    private static Connection Source(string id) => new()
    {
        Id = id,
        Name = id,
        Role = ConnectionRole.Source,
        Type = "adls",
        Config = new Dictionary<string, string?>
        {
            ["account"] = "oldaccount",
            ["container"] = "dataverse",
            ["parquet_container"] = "parquet-old",
            ["tenant_id"] = "tenant",
            ["client_id"] = "client",
            ["client_secret"] = "secret",
        },
    };

    private static Connection Destination(string id) => new()
    {
        Id = id,
        Name = id,
        Role = ConnectionRole.Destination,
        Type = "sqlserver",
        Config = new Dictionary<string, string?> { ["host"] = "sql-old", ["database"] = "db", ["user"] = "sa", ["password"] = "secret" },
    };
}

// Por la API, el mismo rechazo es un 409 (antes, un 400 genérico de "pipeline no válido").
public sealed class EditGuardsApiTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public EditGuardsApiTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedClient();
    }

    [Fact]
    public async Task Put_pipeline_with_another_destination_while_busy_returns_409_and_a_rename_returns_200()
    {
        var connections = _factory.Services.GetRequiredService<ConnectionStore>();
        foreach (var id in new[] { "dst-api-a", "dst-api-b" })
        {
            connections.SaveNew(new Connection
            {
                Id = id,
                Name = id,
                Role = ConnectionRole.Destination,
                Type = "sqlserver",
                Config = new Dictionary<string, string?> { ["host"] = "sql", ["database"] = "db", ["user"] = "sa", ["password"] = "secret" },
            });
        }

        connections.SaveNew(new Connection
        {
            Id = "src-api",
            Name = "src-api",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new Dictionary<string, string?> { ["account"] = "acct", ["container"] = "dataverse" },
        });
        var pipeline = new PipelineModel { Id = "pipe-api-guard", Name = "Guard", SourceId = "src-api", DestinationId = "dst-api-a" };
        _factory.Services.GetRequiredService<PipelineStore>().Save(pipeline);
        _factory.Services.GetRequiredService<IJobService>()
            .Create(new Job { Id = "job-api-guard", PipelineId = pipeline.Id, Status = JobStatus.Running });

        var moved = await _client.PutAsJsonAsync($"/api/pipelines/{pipeline.Id}", pipeline with { DestinationId = "dst-api-b" });
        var renamed = await _client.PutAsJsonAsync($"/api/pipelines/{pipeline.Id}", pipeline with { Name = "Guard 2" });

        Assert.Equal(HttpStatusCode.Conflict, moved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
    }
}
