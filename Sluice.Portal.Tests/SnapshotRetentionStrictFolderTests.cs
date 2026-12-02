using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// I1: la retención solo considera carpetas con el nombre exacto de un snapshot de
// Synapse Link, y una carpeta que no se puede parsear queda retenida, nunca elegible.
public sealed class SnapshotRetentionStrictFolderTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int K = SnapshotRetentionService.KeepLastProcessedSnapshots;

    [Theory]
    [InlineData("2024-05-01T08.00.00Z", true)]
    [InlineData("2024-05-01-backup", false)]
    [InlineData("2024-05-01", false)]
    [InlineData("2024-05-01T08.00.00", false)]
    [InlineData("2024-05-01T08.00.00Z-x", false)]
    public void IsSnapshotFolder_SoloNombreExacto(string name, bool expected) =>
        Assert.Equal(expected, ExcludedEntities.IsSnapshotFolder(name));

    [Fact]
    public void Analyze_CarpetaQueNoSeParsea_QuedaRetenida()
    {
        // Pasa la regex pero no es una fecha válida: fuera del piso, antes se marcaba elegible.
        var snapshots = new List<string> { "2026-02-30T08.00.00Z" };
        snapshots.AddRange(Enumerable.Range(1, K + 2).Select(i => $"2026-05-{i:D2}T08.00.00Z"));
        snapshots.Add("2026-06-24T08.00.00Z");
        var lastProcessed = snapshots[^2];
        var selection = SnapshotSelector.Select(snapshots, lastProcessed, "2026-06-24T08.00.00Z");

        var analysis = SnapshotRetentionService.Analyze(
            Now,
            new AppSettings { SourceSnapshotRetentionDays = 30 },
            snapshots,
            lastProcessed,
            selection);

        Assert.Equal(SnapshotRetentionService.DispositionRetained, analysis.DispositionBySnapshot["2026-02-30T08.00.00Z"]);
        Assert.DoesNotContain("2026-02-30T08.00.00Z", analysis.EligibleForPurge);
    }

    [Fact]
    public async Task SweepAsync_CarpetasAjenas_NoSeBorran()
    {
        var snapshots = new List<string> { "2024-05-01-backup", "2024-05-01" };
        snapshots.AddRange(Enumerable.Range(1, K + 2).Select(i => $"2026-05-{i:D2}T08.00.00Z"));
        snapshots.Add("2026-06-24T08.00.00Z");
        var lastProcessed = snapshots[^2];

        var adls = new RecordingAdlsClient(snapshots, "2026-06-24T08.00.00Z");
        var service = new SnapshotRetentionService(
            new SinglePipelineService(lastProcessed),
            new NoRunningJobs(),
            new SingleAdlsClientFactory(adls),
            new RecordingActivityLog(),
            NullLogger<SnapshotRetentionService>.Instance);

        // 60 días: los snapshots con nombre válido quedan retenidos por antigüedad.
        var result = await service.SweepAsync(
            Now,
            new AppSettings
            {
                SourceSnapshotRetentionDays = 60,
                SourceSnapshotRetentionDryRun = false,
                SourceSnapshotRetentionRequireParquet = false,
            });

        Assert.Equal(0, result.Deleted);
        Assert.Empty(adls.DeletedFolders);
    }

    private sealed class NoRunningJobs : IJobService
    {
        public IReadOnlyList<Job> ListRunning() => [];
        public Job Create(Job job) => throw new NotSupportedException();
        public Job? Get(string id) => throw new NotSupportedException();
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            throw new NotSupportedException();
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => throw new NotSupportedException();
        public Job? Update(string id, Job job) => throw new NotSupportedException();
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new NotSupportedException();
    }

    private sealed class SinglePipelineService(string lastProcessed) : IPipelineService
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
        public PipelineState GetState(string pipelineId) => new() { PipelineId = pipelineId, LastProcessedSnapshot = lastProcessed };
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    // Lista tal cual, sin filtrar: el filtro que importa es el del servicio.
    private sealed class RecordingAdlsClient(IReadOnlyList<string> snapshots, string? settled) : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(settled);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default)
        {
            DeletedFolders.Add(snapshotFolder);
            return Task.CompletedTask;
        }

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

    private sealed class SingleAdlsClientFactory(RecordingAdlsClient client) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(client);

        // Sin certificación de parquet (RequireParquet = false): el store no se usa.
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IParquetStore>(null!);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }
}
