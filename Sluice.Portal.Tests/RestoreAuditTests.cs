using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// A1 en el restore: cortado antes de tocar nada queda como Cancelled; cortado después sigue hasta el
// final (también al terminar un restore a medias); y si el re-sync no se puede encolar tras mover los
// ficheros, el registro dice que el punto sí se restauró (no "No se pudo restaurar").
public sealed class RestoreAuditTests : IDisposable
{
    private const string PipelineId = "pipe-restore-audit";
    private const string S1 = "2026-07-01T08.25.48Z";
    private const string S2 = "2026-07-01T20.25.48Z";

    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly CdmEntitySchema Schema = new()
    {
        EntityName = "t",
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
        ],
    };

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-restore-audit-" + Guid.NewGuid().ToString("N"));
    private readonly IParquetStore _store;
    private readonly RecordingAuditLog _audit = new();

    public RestoreAuditTests()
    {
        Directory.CreateDirectory(_dataDir);
        _store = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_restore_cancelled_before_it_touches_anything_is_recorded_as_cancelled()
    {
        var (stateStore, orchestration, _) = Orchestration();
        await PublishTwoChangedTablesAsync(stateStore);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1, new CancellationToken(canceled: true)));

        Assert.Equal(S2, stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
        Assert.Equal(3, await CountAsync("a"));
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.restore", AuditOutcome.Cancelled), (entry.Action, entry.Outcome));
    }

    // El cliente corta tras mover la primera tabla: el restore termina las dos y encola la recarga.
    [Fact]
    public async Task A_restore_cancelled_after_moving_a_table_finishes_and_is_recorded()
    {
        using var cts = new CancellationTokenSource();
        var (stateStore, orchestration, artifacts) = Orchestration();
        artifacts.OnRestore = cts.Cancel;
        await PublishTwoChangedTablesAsync(stateStore);

        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1, cts.Token);

        Assert.NotNull(job);
        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.restore", AuditOutcome.Ok, job!.Id), (entry.Action, entry.Outcome, entry.JobId));
    }

    // Un restore a medias deja una tabla marcada sin mover; el reintento la mueve primero
    // (FinishPendingRestoreAsync) y un corte ahí tampoco lo deja a medias.
    [Fact]
    public async Task Finishing_a_half_done_restore_is_not_cut_short_by_a_cancellation()
    {
        var (stateStore, orchestration, artifacts) = Orchestration();
        await PublishTwoChangedTablesAsync(stateStore);
        artifacts.FailNextRestore = true;
        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.NotEmpty(stateStore.GetOrCreate(PipelineId).PendingRestore);

        using var cts = new CancellationTokenSource();
        artifacts.OnRestore = cts.Cancel;
        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1, cts.Token);

        Assert.NotNull(job);
        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Empty(state.PendingRestore);
        Assert.Null(state.RestoreInProgress);
        Assert.Equal(
            [("pipeline.restore", AuditOutcome.Error), ("pipeline.restore", AuditOutcome.Ok)],
            _audit.Entries.Select(e => (e.Action, e.Outcome)));
    }

    // Los ficheros ya volvieron atrás y el estado está rebobinado; solo falla encolar la recarga.
    [Fact]
    public async Task A_resync_that_fails_after_moving_the_files_is_recorded_as_a_partial_restore()
    {
        var (stateStore, orchestration, _) = Orchestration(failEnqueue: true);
        await PublishTwoChangedTablesAsync(stateStore);

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(S1, state.LastProcessedSnapshot);
        Assert.Equal(["a", "b"], state.PendingReload.Order(StringComparer.Ordinal));
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.restore", AuditOutcome.Error, S1), (entry.Action, entry.Outcome, entry.Target));
        Assert.Equal(
            $"Restaurado el punto {S1} en {PipelineId}, pero no se pudo lanzar la recarga en SQL de a, b: Fallo simulado al encolar.",
            entry.Message);
    }

    // "a" y "b" cambiaron desde S1 (2→3 y 5→6 filas).
    private async Task PublishTwoChangedTablesAsync(PipelineStateStore stateStore)
    {
        var atS1 = (int rows) => new ParquetVersion { Table = new TableState { RowCount = rows, LastSnapshot = S1 }, PipelineSnapshot = S1 };
        await PublishAsync("a", 2, new ParquetVersion());
        await PublishAsync("a", 3, atS1(2));
        await PublishAsync("b", 5, new ParquetVersion());
        await PublishAsync("b", 6, atS1(5));
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S2,
            Tables = new()
            {
                ["a"] = new() { RowCount = 3, LastSnapshot = S2 },
                ["b"] = new() { RowCount = 6, LastSnapshot = S2 },
            },
        });
    }

    private async Task PublishAsync(string entity, int rows, ParquetVersion archiveAs)
    {
        var path = Path.Combine(_dataDir, "staging", Guid.NewGuid().ToString("N") + ".parquet");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (var file = File.Create(path))
        {
            await ParquetMaterializer.WriteToStreamAsync(file, Schema, Enumerable.Range(0, rows)
                .Select(_ => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = Now })
                .ToList());
        }

        await ParquetVersions.PublishAsync(_store, PipelineId, entity, path, rows, $"{{\"rows\":{rows}}}", archiveAs, Now);
    }

    private Task<long> CountAsync(string entity) =>
        _store.CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, entity));

    private (PipelineStateStore State, OrchestrationService Orchestration, TokenHonouringArtifacts Artifacts) Orchestration(bool failEnqueue = false)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var jobs = new JobService(new JobStore(options));
        var tasks = new TaskStore(options, new SettingsStore(options));
        var stateStore = new PipelineStateStore(options);
        var pipelines = new SinglePipelineService(PipelineId);
        var artifacts = new TokenHonouringArtifacts(new ParquetArtifactService(pipelines, new StoreFactory(_store), _audit, options, jobs, tasks));
        var orchestration = new OrchestrationService(
            options, pipelines, jobs, failEnqueue ? new FailingEnqueueTasks(tasks) : tasks,
            new WorkerRegistry(options), new IngestManifestStore(options), new ReportStore(options),
            artifacts, _audit, stateStore);
        return (stateStore, orchestration, artifacts);
    }

    // Respeta el token a la entrada de cada llamada, como ADLS. OnRestore corre tras cada restauración;
    // FailNextRestore hace fallar la siguiente antes de mover el fichero (un error de IO a medias).
    private sealed class TokenHonouringArtifacts(IParquetArtifactService inner) : IParquetArtifactService
    {
        public Action? OnRestore { get; set; }
        public bool FailNextRestore { get; set; }

        public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pipelineId, CancellationToken cancellationToken = default) =>
            inner.ListAsync(pipelineId, cancellationToken);

        public Task<Stream?> OpenAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
            inner.OpenAsync(pipelineId, blobPath, cancellationToken);

        public Task<bool> DeleteAsync(AuditActor actor, string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(actor, pipelineId, blobPath, cancellationToken);

        public Task<bool> DeleteUnauditedAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
            inner.DeleteUnauditedAsync(pipelineId, blobPath, cancellationToken);

        public Task<IReadOnlyDictionary<string, IReadOnlyList<ParquetVersion>>> ListAllVersionsAsync(string pipelineId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.ListAllVersionsAsync(pipelineId, cancellationToken);
        }

        public async Task<ParquetVersion> RestoreVersionAsync(
            string pipelineId, string entity, string versionId, ParquetVersion archiveCurrentAs, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextRestore)
            {
                FailNextRestore = false;
                throw new IOException("Fallo simulado al restaurar.");
            }

            var restored = await inner.RestoreVersionAsync(pipelineId, entity, versionId, archiveCurrentAs, cancellationToken);
            OnRestore?.Invoke();
            return restored;
        }

        public Task ArchiveCurrentAsync(string pipelineId, string entity, ParquetVersion info, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return inner.ArchiveCurrentAsync(pipelineId, entity, info, cancellationToken);
        }
    }

    // Cola de tareas que no acepta tareas nuevas (disco lleno, permisos).
    private sealed class FailingEnqueueTasks(ITaskStore inner) : ITaskStore
    {
        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) =>
            throw new IOException("Fallo simulado al encolar.");

        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) =>
            inner.TryClaimAsync(stage, workerId, cancellationToken);

        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) =>
            inner.GetAsync(taskId, stage, cancellationToken);

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) =>
            inner.HeartbeatAsync(taskId, stage, workerId, cancellationToken);

        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) =>
            inner.CompleteAsync(taskId, stage, workerId, cancellationToken);

        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default) =>
            inner.FailAsync(taskId, stage, workerId, error, cancellationToken);

        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) =>
            inner.ReclaimExpiredLeasesAsync(cancellationToken);

        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => inner.CountByStatus(stage, status);

        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) =>
            inner.CancelJobTasksAsync(jobId, cancellationToken);

        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) =>
            inner.FindLiveClaimAsync(pipelineId, cancellationToken);
    }

    private sealed class StoreFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SinglePipelineService(string id) : IPipelineService
    {
        public IReadOnlyList<PipelineModel> List() => throw new NotSupportedException();

        public PipelineModel? Get(string pipelineId) => pipelineId == id
            ? new PipelineModel { Id = id, Name = id, SourceId = "src-1", DestinationId = "dst-1" }
            : null;

        public PipelineModel Create(AuditActor actor, PipelineModel pipeline) => throw new NotSupportedException();
        public Task<PipelineModel?> UpdateAsync(AuditActor actor, string pipelineId, PipelineModel pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineModel? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string pipelineId, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }
}
