using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// D7: el catálogo de A lee el estado de todos los pipelines de su fuente solo para pintar la retención.
// Con el pipeline_state.json de un hermano B ilegible, A debe seguir obteniendo su catálogo (el
// scheduler lo pide en cada poll), sin carpetas elegibles para purga y con un aviso que nombre a B.
// El estado propio de A ilegible sigue fallando.
public sealed class SnapshotCatalogUnreadableSiblingStateTests : IDisposable
{
    private const string SourceId = "src-shared";

    // 20 snapshots procesados de hace más de 30 días: con el piso de 14, 6 serían elegibles.
    private static readonly IReadOnlyList<string> Snapshots = Enumerable.Range(0, 20)
        .Select(h => new DateTimeOffset(2025, 1, 1, h, 0, 0, TimeSpan.Zero).ToString("yyyy-MM-dd'T'HH'.'mm'.'ss'Z'"))
        .ToList();

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-catalog-sibling-" + Guid.NewGuid().ToString("N"));
    private readonly CapturingLoggerProvider _logs = new();

    public SnapshotCatalogUnreadableSiblingStateTests() => DataDirectoryInitializer.EnsureLayout(_dataDir);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Readable_sibling_state_shows_eligible_folders()
    {
        var service = CreateService();

        var catalog = await service.GetCatalogAsync("pipe-a");

        Assert.True(catalog.EligibleRetentionPurgeCount > 0);
    }

    [Fact]
    public async Task Unreadable_sibling_state_still_returns_the_catalog_without_eligible_folders_and_names_the_sibling()
    {
        var service = CreateService();
        Corrupt("pipe-b");

        var catalog = await service.GetCatalogAsync("pipe-a");

        Assert.Equal(Snapshots[^1], catalog.LastProcessedSnapshot);
        Assert.Equal(Snapshots.Count, catalog.Snapshots.Count);
        Assert.Equal(0, catalog.EligibleRetentionPurgeCount);
        Assert.DoesNotContain(catalog.Snapshots, s => s.RetentionDisposition == SnapshotRetentionService.DispositionEligible);
        Assert.Contains(_logs.Messages, m => m.Contains("pipe-b"));
    }

    [Fact]
    public async Task Unreadable_own_state_still_fails()
    {
        var service = CreateService();
        Corrupt("pipe-a");

        await Assert.ThrowsAsync<JsonException>(() => service.GetCatalogAsync("pipe-a"));
    }

    private SnapshotCatalogService CreateService()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var states = new PipelineStateStore(options);
        foreach (var id in new[] { "pipe-a", "pipe-b" })
        {
            states.Save(new PipelineState { PipelineId = id, LastProcessedSnapshot = Snapshots[^1] });
        }

        var factory = new LoggerFactory([_logs]);
        return new SnapshotCatalogService(
            options,
            new StatePipelineService(states, "pipe-a", "pipe-b"),
            new StubAdlsClientFactory(),
            new SettingsStore(options),
            factory.CreateLogger<SnapshotCatalogService>());
    }

    private void Corrupt(string pipelineId)
    {
        var path = Path.Combine(_dataDir, pipelineId, "state", "pipeline_state.json");
        Assert.True(File.Exists(path));
        File.WriteAllText(path, "{ no es json");
    }

    // Pipelines que comparten fuente; el estado se lee del PipelineStateStore real.
    private sealed class StatePipelineService(PipelineStateStore states, params string[] ids) : IPipelineService
    {
        public Pipeline? Get(string id) => ids.Contains(id)
            ? new Pipeline { Id = id, Name = id, SourceId = SourceId, DestinationId = "dst", Enabled = true }
            : null;

        public IReadOnlyList<Pipeline> List() => ids.Select(id => Get(id)!).ToList();
        public PipelineState GetState(string pipelineId) => states.GetOrCreate(pipelineId);
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    private sealed class StubAdlsClientFactory : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(new StubAdlsClient());

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class StubAdlsClient : IAdlsClient
    {
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Snapshots[^1]);
        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult(Snapshots);
        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult(new SnapshotIntegrity(true, null, null));
        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CdmEntitySchema { EntityName = entity, Attributes = [] });

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(string snapshot, string entity, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
