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

// Una sola copia local por tabla, que no se acumula: se quita al archivar o restaurar la tabla y, con
// todas las del pipeline, al borrarlo (el reset hace lo mismo con RemovePipeline).
public sealed class ConsolidatedCacheCleanupTests : IDisposable
{
    private const string PipelineId = "pipe-cache-clean";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-cache-clean-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly ConsolidatedCache _cache;
    private readonly PipelineService _pipelines;
    private readonly ParquetArtifactService _artifacts;
    private readonly LocalParquetStore _store;

    public ConsolidatedCacheCleanupTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        var pipelineStore = new PipelineStore(_options);
        pipelineStore.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        var jobs = new JobService(new JobStore(_options));
        var tasks = new TaskStore(_options, new SettingsStore(_options));
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        _pipelines = TestPipelines.Create(_options, pipelineStore, connections, jobs: jobs, tasks: tasks);
        _store = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        _artifacts = new ParquetArtifactService(_pipelines, new StoreFactory(_store), new RecordingAuditLog(), _options, jobs, tasks);
        _cache = new ConsolidatedCache(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Archiving_a_table_removes_its_local_copy()
    {
        var copy = await SeedCopyAsync("acct");
        await _store.UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "acct"), new MemoryStream([1, 2, 3]));

        await _artifacts.ArchiveCurrentAsync(PipelineId, "acct", new ParquetVersion());

        Assert.False(File.Exists(copy));
        Assert.False(File.Exists(copy + ".json"));
    }

    [Fact]
    public async Task Restoring_a_table_removes_its_local_copy()
    {
        var copy = await SeedCopyAsync("acct");

        // La versión no existe: el restore falla, pero la copia ya no sirve y se ha quitado antes.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _artifacts.RestoreVersionAsync(PipelineId, "acct", "v-missing", new ParquetVersion()));

        Assert.False(File.Exists(copy));
    }

    [Fact]
    public async Task Deleting_the_pipeline_removes_all_its_local_copies()
    {
        var first = await SeedCopyAsync("acct");
        var second = await SeedCopyAsync("other");

        Assert.Null(await _pipelines.DeleteAsync(AuditActor.Ui(), PipelineId, wipeState: false));

        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.False(Directory.Exists(Path.GetDirectoryName(first)));
    }

    // Una copia válida tal como la deja Store: el fichero y su .json con ETag y tamaño.
    private async Task<string> SeedCopyAsync(string entity)
    {
        var staging = Path.Combine(_dataDir, $"{entity}.staging.parquet");
        await File.WriteAllBytesAsync(staging, [1, 2, 3, 4]);
        _cache.Store(PipelineId, entity, staging, new ParquetFileProperties("etag-1", 4));
        var path = _cache.GetPath(PipelineId, entity);
        Assert.True(File.Exists(path));
        return path;
    }

    private sealed class StoreFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
