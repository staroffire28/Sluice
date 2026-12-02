using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Sin SettingsStore (se construye así en tests y herramientas) el ingest no sabe cuántos días se
// guardan las versiones del parquet. Antes podaba con 0 días, que borra todas las versiones sin
// vuelta atrás; ahora no poda. Con los ajustes por defecto (7 días), la versión reciente sigue.
public sealed class IngestExecutorPruneWithoutSettingsTests : IDisposable
{
    private const string PipelineId = "pipe-prune";
    private const string JobId = "job-prune";
    private const string Snapshot = "2026-06-08T10.00.00Z";
    private const string CurrentFolder = "2026-06-08T11.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-prune-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly LocalParquetStore _portal;

    public IngestExecutorPruneWithoutSettingsTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _jobs = new JobService(new JobStore(_options));
        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        _portal = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_settings_store_the_ingest_keeps_every_version()
    {
        var version = await ArchiveVersionAsync(daysAgo: 1);

        await RunAsync(settings: null);

        Assert.True(await _portal.ParquetExistsAsync(ParquetVersions.ParquetPath(PipelineId, "old", version)));
    }

    [Fact]
    public async Task With_the_default_settings_a_recent_version_is_kept()
    {
        var version = await ArchiveVersionAsync(daysAgo: 1);

        await RunAsync(new SettingsStore(_options));

        Assert.True(await _portal.ParquetExistsAsync(ParquetVersions.ParquetPath(PipelineId, "old", version)));
    }

    private async Task<string> ArchiveVersionAsync(int daysAgo)
    {
        var archivedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo);
        await _portal.UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "old"), new MemoryStream([1, 2, 3]));
        return await ParquetVersions.ArchiveCurrentAsync(_portal, PipelineId, "old", new ParquetVersion
        {
            PipelineSnapshot = archivedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
        }, archivedAt);
    }

    private async Task RunAsync(SettingsStore? settings)
    {
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            _jobs,
            TestPipelines.Create(_options, new PipelineStore(_options), connections),
            new PipelineStateStore(_options),
            new TablePauseStore(_options),
            new FakeAdlsFactory(new OneSnapshotClient(), _portal),
            new IngestManifestStore(_options),
            _options,
            NullLogger<IngestExecutor>.Instance,
            settings: settings);

        await executor.ExecuteAsync(new PipelineTask { Id = "task-ingest", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        Assert.Equal(Snapshot, new PipelineStateStore(_options).GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // Un snapshot cerrado con una entidad "good" de una fila.
    private sealed class OneSnapshotClient : IAdlsClient
    {
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(CurrentFolder);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([Snapshot, CurrentFolder]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(snapshot == Snapshot ? ["good"] : []);

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CdmEntitySchema
            {
                EntityName = entity,
                Attributes =
                [
                    new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                    new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
                ],
            });

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z";
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
