using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// Borrar un parquet a mano (UI o API) no puede pisar a un job en curso ni dejar sin consolidado a una
// tabla que sigue en el pipeline: el siguiente ingest la reconstruiría solo con los snapshots nuevos.
public sealed class ParquetDeleteGuardTests : IDisposable
{
    private const string PipelineId = "pipe-del";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-parquet-delete-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly LocalParquetStore _store;
    private readonly ParquetArtifactService _service;

    public ParquetDeleteGuardTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        var pipelineStore = new PipelineStore(_options);
        pipelineStore.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _jobs = new JobService(new JobStore(_options));
        var tasks = new TaskStore(_options, new SettingsStore(_options));
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        _store = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        _service = new ParquetArtifactService(
            TestPipelines.Create(_options, pipelineStore, connections, jobs: _jobs, tasks: tasks),
            new StoreFactory(_store), new RecordingAuditLog(), _options, _jobs, tasks);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_while_a_job_runs_is_rejected_and_keeps_the_file()
    {
        var path = await SeedParquetAsync($"{PipelineId}/job-1/acct.parquet");
        _jobs.Create(new Job { Id = "job-run", PipelineId = PipelineId, Status = JobStatus.Running, StartedAt = DateTimeOffset.UtcNow });

        var busy = await Assert.ThrowsAsync<PipelineBusyException>(() => _service.DeleteAsync(AuditActor.Ui(), PipelineId, path));
        Assert.Equal("Error.PipelineRunning", busy.MessageKey);

        Assert.True(await _store.ParquetExistsAsync(path));
    }

    [Fact]
    public async Task The_consolidated_and_schema_of_a_table_in_the_state_are_not_deleted()
    {
        var consolidated = await SeedParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "acct"));
        var schema = IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, "acct");
        await _store.UploadTextAsync(schema, "{}");
        var states = new PipelineStateStore(_options);
        states.Save(states.GetOrCreate(PipelineId) with
        {
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase) { ["acct"] = new TableState { RowCount = 1 } },
        });

        var rejected = await Assert.ThrowsAsync<LocalizedException>(() => _service.DeleteAsync(AuditActor.Ui(), PipelineId, consolidated));
        Assert.Equal(("Error.Parquet.TableInPipeline", "acct"), (rejected.MessageKey, rejected.MessageArgs.Single()));
        // El schema no aparece en el listado del store: no se borra por esta vía.
        Assert.False(await _service.DeleteAsync(AuditActor.Ui(), PipelineId, schema));
        // Otra forma de nombrar el mismo fichero tampoco lo borra.
        Assert.False(await _service.DeleteAsync(AuditActor.Ui(), PipelineId, $"{PipelineId}/./acct.parquet"));

        Assert.True(await _store.ParquetExistsAsync(consolidated));
        Assert.NotNull(await _store.ReadTextAsync(schema));
    }

    // Un consolidado que ya no está en el estado (p. ej. una tabla que dejó de exportarse) sí se borra.
    [Fact]
    public async Task The_consolidated_of_a_table_not_in_the_state_is_deleted()
    {
        var consolidated = await SeedParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "gone"));

        Assert.True(await _service.DeleteAsync(AuditActor.Ui(), PipelineId, consolidated));

        Assert.False(await _store.ParquetExistsAsync(consolidated));
    }

    // U2: lo que dice CanDelete (lo que usa la página para ofrecer Eliminar) es lo que pasa al
    // borrar, para cada tipo de fichero listado: si dice que sí, se borra; si dice que no, el borrado
    // lo rechaza con su clave y el fichero sigue.
    [Theory]
    [InlineData("acct.parquet", false)]       // consolidado de una tabla del estado
    [InlineData("ACCT.parquet", false)]       // el mismo, con otra caja (la regla no distingue)
    [InlineData("gone.parquet", true)]        // consolidado de una tabla que ya no está en el estado
    [InlineData("job-1/acct.parquet", true)]  // un fichero suelto bajo una carpeta
    public async Task CanDelete_matches_what_deleting_the_file_does(string relative, bool expected)
    {
        var path = await SeedParquetAsync($"{PipelineId}/{relative}");
        var states = new PipelineStateStore(_options);
        states.Save(states.GetOrCreate(PipelineId) with
        {
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase) { ["acct"] = new TableState { RowCount = 1 } },
        });

        var canDelete = ParquetArtifactService.CanDelete(PipelineId, path, states.GetOrCreate(PipelineId).Tables.Keys);

        Assert.Equal(expected, canDelete);
        if (canDelete)
        {
            Assert.True(await _service.DeleteAsync(AuditActor.Ui(), PipelineId, path));
            Assert.False(await _store.ParquetExistsAsync(path));
        }
        else
        {
            var rejected = await Assert.ThrowsAsync<LocalizedException>(() => _service.DeleteAsync(AuditActor.Ui(), PipelineId, path));
            Assert.Equal("Error.Parquet.TableInPipeline", rejected.MessageKey);
            Assert.True(await _store.ParquetExistsAsync(path));
        }
    }

    // Fuera del pipeline: ni se ofrece ni se borra.
    [Fact]
    public async Task CanDelete_is_false_outside_the_pipeline_and_deleting_does_nothing()
    {
        var other = await SeedParquetAsync("pipe-other/acct.parquet");

        Assert.False(ParquetArtifactService.CanDelete(PipelineId, other, []));
        Assert.False(await _service.DeleteAsync(AuditActor.Ui(), PipelineId, other));
        Assert.True(await _store.ParquetExistsAsync(other));
    }

    // Los rechazos del borrado llegan a la UI por su clave (ErrorText): cada una existe en los dos
    // idiomas, con su texto propio en inglés.
    [Theory]
    [InlineData("Error.Parquet.TableInPipeline")]
    [InlineData("Error.PipelineRunning")]
    [InlineData("Error.PipelineStopping")]
    [InlineData("Error.PipelineLocked")]
    public void Each_delete_rejection_key_exists_in_both_languages(string key)
    {
        var resources = new System.Resources.ResourceManager("Sluice.Portal.Resources.SharedResource", typeof(SharedResource).Assembly);
        var es = resources.GetString(key, System.Globalization.CultureInfo.InvariantCulture);
        var en = resources.GetString(key, System.Globalization.CultureInfo.GetCultureInfo("en"));

        Assert.False(string.IsNullOrWhiteSpace(es));
        Assert.False(string.IsNullOrWhiteSpace(en));
        Assert.NotEqual(es, en);
    }

    private async Task<string> SeedParquetAsync(string path)
    {
        await _store.UploadParquetAsync(path, new MemoryStream([1, 2, 3]));
        return path;
    }

    private sealed class StoreFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
