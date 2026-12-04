using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// I6: el suelo de la purga es el snapshot procesado más antiguo de todos los pipelines que leen
// la misma fuente; si alguno no tiene estado, tiene un job en curso o le falta el parquet
// consolidado, no se purga esa fuente.
public sealed partial class SnapshotRetentionSharedSourceTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int K = SnapshotRetentionService.KeepLastProcessedSnapshots;

    private static readonly List<string> Snapshots = Enumerable.Range(1, K + 10)
        .Select(i => $"2026-05-{i:D2}T08.00.00Z")
        .Append("2026-06-24T08.00.00Z")
        .ToList();

    private static readonly string Newest = Snapshots[^2];

    [Fact]
    public async Task OtroPipelineMasAtrasado_ProtegeSusSnapshots()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, null, null,
            ("pipe-a", "src-1", Newest),
            ("pipe-b", "src-1", "2026-05-03T08.00.00Z"));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(adls.DeletedFolders);
    }

    [Fact]
    public async Task OtroPipelineSinEstado_NoSePurga()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, null, null,
            ("pipe-a", "src-1", Newest),
            ("pipe-c", "src-1", null));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(adls.DeletedFolders);
    }

    [Fact]
    public async Task PipelineDeOtraFuente_NoCuenta()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, null, null,
            ("pipe-a", "src-1", Newest),
            ("pipe-d", "src-2", null));

        // Procesados 24, piso 14: los 10 más viejos superan los 7 días.
        Assert.Equal(10, result.Deleted);
        Assert.Equal(Snapshots.Take(10), adls.DeletedFolders);
    }

    // Un Force de B relee carpetas antiguas sin bajar aún su LastProcessedSnapshot.
    [Fact]
    public async Task OtroPipelineConJobEnCurso_NoSePurga()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, "pipe-b", null,
            ("pipe-a", "src-1", Newest),
            ("pipe-b", "src-1", Newest));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(adls.DeletedFolders);
    }

    [Fact]
    public async Task OtroPipelineSinParquetConsolidado_NoSePurga()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var result = await Sweep(adls, null, new HashSet<string> { "pipe-a/custtable.parquet" },
            ("pipe-a", "src-1", Newest),
            ("pipe-b", "src-1", Newest));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(adls.DeletedFolders);
    }

    // running: pipeline con un job en curso. consolidated: si se da, se exige el parquet de custtable.
    private static Task<SnapshotRetentionSweepResult> Sweep(
        RecordingAdlsClient adls,
        string? running,
        IReadOnlySet<string>? consolidated,
        params (string Id, string SourceId, string? LastProcessed)[] pipelines)
    {
        var service = new SnapshotRetentionService(
            new PipelinesWithState(pipelines),
            new RunningJobs(running),
            new SingleAdlsClientFactory(adls, consolidated),
            new RecordingActivityLog(),
            NullLogger<SnapshotRetentionService>.Instance);

        return service.SweepAsync(
            Now,
            new AppSettings
            {
                SourceSnapshotRetentionDays = 7,
                SourceSnapshotRetentionDryRun = false,
                SourceSnapshotRetentionRequireParquet = consolidated is not null,
            });
    }

    private sealed class RunningJobs(string? pipelineId) : IJobService
    {
        public IReadOnlyList<Job> ListRunning() => pipelineId is null
            ? []
            : [new Job { Id = "job-run", PipelineId = pipelineId, Type = JobType.Force, Status = JobStatus.Running }];
        public Job Create(Job job) => throw new NotSupportedException();
        public Job? Get(string id) => throw new NotSupportedException();
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            throw new NotSupportedException();
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => throw new NotSupportedException();
        public Job? Update(string id, Job job) => throw new NotSupportedException();
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new NotSupportedException();
    }

    private sealed class PipelinesWithState((string Id, string SourceId, string? LastProcessed)[] rows) : IPipelineService
    {
        private readonly List<Pipeline> _pipelines = rows
            .Select(r => new Pipeline
            {
                Id = r.Id,
                Name = r.Id,
                SourceId = r.SourceId,
                DestinationId = "dst-1",
                Enabled = true,
            })
            .ToList();

        public IReadOnlyList<Pipeline> List() => _pipelines;
        public Pipeline? Get(string id) => _pipelines.FirstOrDefault(p => p.Id == id);
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => new()
        {
            PipelineId = pipelineId,
            LastProcessedSnapshot = rows.First(r => r.Id == pipelineId).LastProcessed,
            Tables = new() { ["custtable"] = new TableState() },
        };
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    private sealed class RecordingAdlsClient(IReadOnlyList<string> snapshots, string? settled) : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(settled);

        // Lo ya borrado deja de listarse, como en el lago.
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

    // Solo responde a Exists, que es lo que usa la certificación con estado.
    private sealed class ConsolidatedStore(IReadOnlySet<string> paths) : IParquetStore
    {
        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(paths.Contains(blobPath));

        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SingleAdlsClientFactory(RecordingAdlsClient client, IReadOnlySet<string>? consolidated) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(client);

        // Sin certificación de parquet (consolidated null): el store no se usa.
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IParquetStore>(consolidated is null ? null! : new ConsolidatedStore(consolidated));

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }
}
