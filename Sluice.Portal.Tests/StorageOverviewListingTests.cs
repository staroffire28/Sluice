using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// R5: el Panel certifica el parquet contra el listado que ya tiene, sin un Exists por tabla.
public sealed class StorageOverviewListingTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-overview-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task GetPipelineAsync_500Tablas_SinExists()
    {
        var entities = Enumerable.Range(1, 500).Select(i => $"Table{i:D3}").ToList();
        var store = new CountingParquetStore(entities.Select(e => $"pipe-1/{e}.parquet"));
        var service = Service(store, entities);

        var stats = await service.GetPipelineAsync("pipe-1");

        Assert.NotNull(stats);
        Assert.False(stats.Unavailable);
        Assert.True(stats.ParquetCertified);
        Assert.Equal(500, stats.ParquetFileCount);
        Assert.Equal(0, store.ExistsCalls);
    }

    [Fact]
    public async Task GetPipelineAsync_FaltaUnConsolidado_NoCertifica()
    {
        var entities = Enumerable.Range(1, 5).Select(i => $"Table{i:D3}").ToList();
        // Table005 solo tiene versiones, no consolidado: no cuenta.
        var store = new CountingParquetStore(
            entities.Take(4).Select(e => $"pipe-1/{e}.parquet")
                .Append("pipe-1/_versions/Table005/2026-06-01T08.00.00Z.parquet"));
        var service = Service(store, entities);

        var stats = await service.GetPipelineAsync("pipe-1");

        Assert.NotNull(stats);
        Assert.False(stats.ParquetCertified);
        Assert.Equal(0, store.ExistsCalls);
    }

    private StorageOverviewService Service(CountingParquetStore store, IEnumerable<string> entities)
    {
        var pipelines = new SinglePipelineService(new PipelineState
        {
            PipelineId = "pipe-1",
            LastProcessedSnapshot = "2026-06-01T08.00.00Z",
            Tables = entities.ToDictionary(e => e, _ => new TableState()),
        });
        var factory = new StoreFactory(store);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        return new StorageOverviewService(
            pipelines,
            factory,
            new ParquetArtifactService(pipelines, factory, null!, options, new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options))),
            new SettingsStore(options),
            NullLogger<StorageOverviewService>.Instance);
    }

    private sealed class CountingParquetStore(IEnumerable<string> paths) : IParquetStore
    {
        private readonly List<string> _paths = paths.ToList();

        public int ExistsCalls { get; private set; }

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            ExistsCalls++;
            return Task.FromResult(_paths.Contains(blobPath, StringComparer.Ordinal));
        }

        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ParquetArtifact>>(_paths
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal))
                .Select(p => new ParquetArtifact(p, 10, null))
                .ToList());

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StoreFactory(CountingParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(new EmptySource());

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IParquetStore>(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class EmptySource : IAdlsClient
    {
        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));
        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<string> StreamEntityCsvLinesAsync(string snapshot, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class SinglePipelineService(PipelineState state) : IPipelineService
    {
        private readonly Pipeline _pipeline = new()
        {
            Id = "pipe-1",
            Name = "Sales",
            SourceId = "src-1",
            DestinationId = "dst-1",
            Enabled = true,
        };

        public IReadOnlyList<Pipeline> List() => [_pipeline];
        public Pipeline? Get(string id) => id == _pipeline.Id ? _pipeline : null;
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => state;
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }
}
