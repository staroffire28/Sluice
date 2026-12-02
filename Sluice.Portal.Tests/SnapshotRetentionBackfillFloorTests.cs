using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// D1: una tabla reanudada relee desde el primer snapshot que se saltó en pausa (PendingBackfill). La
// retención no purga ese snapshot ni los posteriores: es un suelo, como el de LastProcessedSnapshot.
public sealed class SnapshotRetentionBackfillFloorTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int K = SnapshotRetentionService.KeepLastProcessedSnapshots;

    private static readonly List<string> Snapshots = Enumerable.Range(1, K + 10)
        .Select(i => $"2026-05-{i:D2}T08.00.00Z")
        .Append("2026-06-24T08.00.00Z")
        .ToList();

    [Fact]
    public async Task No_purga_desde_el_primer_snapshot_pendiente_de_backfill()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, new PipelineState
        {
            PipelineId = "pipe-a",
            LastProcessedSnapshot = Snapshots[^2],
            PendingBackfill = new() { ["custtable"] = "2026-05-05T08.00.00Z", ["vendtable"] = "2026-05-09T08.00.00Z" },
        });

        Assert.Equal(4, result.Deleted);
        Assert.Equal(Snapshots.Take(4), adls.DeletedFolders);
    }

    [Fact]
    public async Task Sin_backfill_purga_como_siempre()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, new PipelineState { PipelineId = "pipe-a", LastProcessedSnapshot = Snapshots[^2] });

        // Procesados 24, piso 14: los 10 más viejos superan los 7 días.
        Assert.Equal(10, result.Deleted);
    }

    private static Task<SnapshotRetentionSweepResult> Sweep(RecordingAdlsClient adls, PipelineState state) =>
        new SnapshotRetentionService(
            new SinglePipelineService(state),
            new NoRunningJobs(),
            new SingleAdlsClientFactory(adls),
            new RecordingActivityLog(),
            NullLogger<SnapshotRetentionService>.Instance)
        .SweepAsync(
            Now,
            new AppSettings
            {
                SourceSnapshotRetentionDays = 7,
                SourceSnapshotRetentionDryRun = false,
                SourceSnapshotRetentionRequireParquet = false,
            });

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

    private sealed class SinglePipelineService(PipelineState state) : IPipelineService
    {
        private readonly Pipeline _pipeline = new()
        {
            Id = state.PipelineId,
            Name = state.PipelineId,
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

    private sealed class RecordingAdlsClient(IReadOnlyList<string> snapshots, string? settled) : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult(settled);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(snapshots.Except(DeletedFolders).ToList());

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
