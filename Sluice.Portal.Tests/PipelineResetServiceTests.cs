using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Reset de pipeline para pruebas (Fase 3): limpia estado + parquets, y opcionalmente trunca
// tablas SQL de destino. Los tres tests son puramente fake (no requieren SQL real): rechazo con
// un job en curso, reset sin truncar (nunca abre SQL) y truncado que falla antes de borrar nada.
// El TRUNCATE exitoso contra una tabla real lo cubre SqlMergeExecutorTruncateTests ([SqlFact]).
public sealed class PipelineResetServiceTests : IDisposable
{
    private readonly string _dataDir;
    private readonly RecordingAuditLog _audit = new();

    public PipelineResetServiceTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pipeline-reset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Un reset bajo un job en curso truncaba SQL y borraba parquets que el job estaba usando,
    // y al terminar el job pisaba el estado reseteado con el viejo. Debe rechazarse sin tocar nada.
    [Fact]
    public async Task ResetAsync_WithRunningJob_IsRejectedAndTouchesNothing()
    {
        const string pipelineId = "pipe-reset-running";
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var stateStore = new PipelineStateStore(options);
        stateStore.Save(new PipelineState { PipelineId = pipelineId, LastProcessedSnapshot = "2026-06-08T10.00.00Z" });

        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = "job-running",
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
        });

        var sqlFactory = new NeverCalledSqlConnectionFactory();
        var service = new PipelineResetService(
            options,
            new FakePipelineService(pipelineId),
            stateStore,
            new FakeParquetArtifactService(pipelineId, [new ParquetArtifact($"{pipelineId}/account.parquet", 10, null)]),
            sqlFactory,
            new NeverCalledSqlMergeExecutor(),
            jobs,
            new TaskStore(options, new SettingsStore(options)),
            _audit,
            new SettingsStore(options));

        await Assert.ThrowsAsync<PipelineBusyException>(() => service.ResetAsync(AuditActor.Ui(), pipelineId, truncateSql: true, acknowledgeHistoryLoss: false));

        Assert.False(sqlFactory.OpenCalled);
        Assert.Equal("2026-06-08T10.00.00Z", stateStore.GetOrCreate(pipelineId).LastProcessedSnapshot);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    [Fact]
    public async Task ResetAsync_WithoutTruncateSql_DeletesParquetsAndResetsState_NeverTouchesSql()
    {
        const string pipelineId = "pipe-reset-1";
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var stateStore = new PipelineStateStore(options);
        stateStore.Save(new PipelineState
        {
            PipelineId = pipelineId,
            LastProcessedSnapshot = "2026-06-08T10.00.00Z",
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new TableState { RowCount = 100 },
                ["contact"] = new TableState { RowCount = 200 },
            },
        });

        var parquet = new FakeParquetArtifactService(pipelineId,
        [
            new ParquetArtifact($"{pipelineId}/account.parquet", 10, null),
            new ParquetArtifact($"{pipelineId}/contact.parquet", 20, null),
        ]);

        // Lo encolado antes del reset contaba con el estado que se descarta.
        var runQueue = new PipelineRunQueue(options);
        runQueue.TryEnqueue(pipelineId, new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));
        runQueue.TryClaim(pipelineId);

        var sqlFactory = new NeverCalledSqlConnectionFactory();
        var service = new PipelineResetService(
            options,
            new FakePipelineService(pipelineId),
            stateStore,
            parquet,
            sqlFactory,
            new NeverCalledSqlMergeExecutor(),
            new JobService(new JobStore(options)),
            new TaskStore(options, new SettingsStore(options)),
            _audit,
            new SettingsStore(options),
            new RunQueueService(runQueue, _audit));

        var result = await service.ResetAsync(AuditActor.Ui(), pipelineId, truncateSql: false, acknowledgeHistoryLoss: false);
        Assert.Null(runQueue.Get(pipelineId));

        Assert.True(result.Completed);
        Assert.True(result.StateReset);
        // 2 parquets + 2 sidecars de schema (borrado incondicional, best-effort).
        Assert.Equal(4, result.ParquetArtifactsDeleted);
        Assert.Empty(result.TablesTruncated);
        Assert.False(sqlFactory.OpenCalled);

        var resetState = stateStore.GetOrCreate(pipelineId);
        Assert.Null(resetState.LastProcessedSnapshot);
        Assert.Empty(resetState.Tables);

        // Una entrada para todo el reset (no una por parquet) y otra por lo descartado de la cola.
        Assert.Equal(
            [("pipeline.queue.discarded", AuditOutcome.Ok), ("pipeline.reset", AuditOutcome.Ok)],
            _audit.Entries.Select(e => (e.Action, e.Outcome)));
        Assert.Contains("4 parquet(s) borrado(s)", _audit.Entries[1].Message);
    }

    // A mitad del reset (borrando parquets) el lock de ejecución sigue tomado y la cola ya está
    // vacía: si no, el scheduler arrancaba lo encolado mientras se borraba y su ingest guardaba un
    // estado avanzado sobre parquets borrados, y la historia no se volvía a procesar nunca.
    [Fact]
    public async Task ResetAsync_holds_the_run_lock_and_empties_the_queue_only_once_it_succeeds()
    {
        const string pipelineId = "pipe-reset-lock";
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var runQueue = new PipelineRunQueue(options);
        runQueue.TryEnqueue(pipelineId, new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));
        var lockFreeDuringReset = false;
        QueuedRun? queuedDuringReset = null;
        string? busyMessage = null;
        var parquet = new FakeParquetArtifactService(pipelineId,
            [new ParquetArtifact($"{pipelineId}/account.parquet", 10, null)],
            onDelete: async () =>
            {
                queuedDuringReset = runQueue.Get(pipelineId);
                try
                {
                    using var _ = await PipelineRunLock.AcquireAsync(_dataDir, pipelineId, TimeSpan.FromMilliseconds(200));
                    lockFreeDuringReset = true;
                }
                catch (PipelineBusyException ex)
                {
                    busyMessage = ex.Message;
                }
            });

        var service = new PipelineResetService(
            options,
            new FakePipelineService(pipelineId),
            new PipelineStateStore(options),
            parquet,
            new NeverCalledSqlConnectionFactory(),
            new NeverCalledSqlMergeExecutor(),
            new JobService(new JobStore(options)),
            new TaskStore(options, new SettingsStore(options)),
            _audit,
            new SettingsStore(options),
            new RunQueueService(runQueue, _audit));

        await service.ResetAsync(AuditActor.Ui(), pipelineId, truncateSql: false, acknowledgeHistoryLoss: false);

        Assert.True(parquet.DeleteCallCount > 0);
        Assert.False(lockFreeDuringReset);
        Assert.Equal("El pipeline está ocupado (arranque o reset en curso).", busyMessage);
        Assert.NotNull(queuedDuringReset);
        Assert.Null(runQueue.Get(pipelineId));
    }

    [Fact]
    public async Task ResetAsync_TruncateFails_StopsWithoutDeletingParquetsOrState()
    {
        const string pipelineId = "pipe-reset-2";
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var stateStore = new PipelineStateStore(options);
        var originalState = new PipelineState
        {
            PipelineId = pipelineId,
            LastProcessedSnapshot = "2026-06-08T10.00.00Z",
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new TableState { RowCount = 100 },
            },
        };
        stateStore.Save(originalState);

        var parquet = new FakeParquetArtifactService(pipelineId,
        [
            new ParquetArtifact($"{pipelineId}/account.parquet", 10, null),
        ]);
        var runQueue = new PipelineRunQueue(options);
        runQueue.TryEnqueue(pipelineId, new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));

        // Conexión nunca se abre de verdad (SqlConnection se construye pero no se llama
        // OpenAsync sobre ella) — el merge executor fake lanza ANTES de tocarla.
        var service = new PipelineResetService(
            options,
            new FakePipelineService(pipelineId),
            stateStore,
            parquet,
            new ConstructOnlySqlConnectionFactory(),
            new ThrowingTruncateSqlMergeExecutor(),
            new JobService(new JobStore(options)),
            new TaskStore(options, new SettingsStore(options)),
            _audit,
            new SettingsStore(options),
            new RunQueueService(runQueue, _audit));

        var result = await service.ResetAsync(AuditActor.Ui(), pipelineId, truncateSql: true, acknowledgeHistoryLoss: false);

        Assert.False(result.Completed);
        var failure = Assert.Single(result.TableTruncateFailures);
        Assert.Equal("account", failure.Entity);

        // No se tocó nada más: ni parquets ni estado, ni lo que el usuario dejó en cola.
        Assert.Equal(0, parquet.DeleteCallCount);
        Assert.NotNull(runQueue.Get(pipelineId));
        var stateAfter = stateStore.GetOrCreate(pipelineId);
        Assert.Equal(originalState.LastProcessedSnapshot, stateAfter.LastProcessedSnapshot);
        Assert.Single(stateAfter.Tables);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Error), (entry.Action, entry.Outcome));
        Assert.Contains("account", entry.Message);
    }

    // D4: con la retención de origen borrando de verdad, el reset reconstruye solo con los snapshots
    // que quedan en el lago y la historia purgada se pierde. Sin acuse se rechaza antes de tocar nada
    // (ni SQL, ni parquet, ni estado, ni la cola), con o sin truncado, como en la página.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResetAsync_with_purging_retention_and_no_acknowledgement_is_rejected_and_touches_nothing(bool truncateSql)
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": false}");
        var (service, stateStore, parquet, sqlFactory, runQueue) = CreateHistoryService("pipe-reset-history-no-ack");

        Assert.True(service.IsHistoryAtRisk());
        var ex = await Assert.ThrowsAsync<ResetHistoryNotAcknowledgedException>(() =>
            service.ResetAsync(AuditActor.Ui(), "pipe-reset-history-no-ack", truncateSql, acknowledgeHistoryLoss: false));

        Assert.Equal("Error.ResetHistoryNotAcknowledged", ex.MessageKey);
        Assert.False(sqlFactory.OpenCalled);
        Assert.Equal(0, parquet.DeleteCallCount);
        Assert.NotNull(runQueue.Get("pipe-reset-history-no-ack"));
        var stateAfter = stateStore.GetOrCreate("pipe-reset-history-no-ack");
        Assert.Equal("2026-06-08T10.00.00Z", stateAfter.LastProcessedSnapshot);
        Assert.Single(stateAfter.Tables);
        // El intento queda como rechazado, no como reset hecho.
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    [Fact]
    public async Task ResetAsync_with_purging_retention_and_acknowledgement_resets()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": false}");
        var (service, stateStore, parquet, _, _) = CreateHistoryService("pipe-reset-history-ack");

        var result = await service.ResetAsync(AuditActor.Ui(), "pipe-reset-history-ack", truncateSql: false, acknowledgeHistoryLoss: true);

        Assert.True(result.Completed);
        Assert.True(parquet.DeleteCallCount > 0);
        Assert.Null(stateStore.GetOrCreate("pipe-reset-history-ack").LastProcessedSnapshot);
    }

    // settings.json ilegible no deja saber si la retención borra: se trata como en riesgo.
    [Fact]
    public async Task ResetAsync_with_unreadable_settings_needs_acknowledgement()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{ esto no es json");
        var (service, stateStore, parquet, _, _) = CreateHistoryService("pipe-reset-history-unreadable");

        Assert.True(service.IsHistoryAtRisk());
        await Assert.ThrowsAsync<ResetHistoryNotAcknowledgedException>(() =>
            service.ResetAsync(AuditActor.Ui(), "pipe-reset-history-unreadable", truncateSql: false, acknowledgeHistoryLoss: false));

        Assert.Equal(0, parquet.DeleteCallCount);
        Assert.Equal("2026-06-08T10.00.00Z", stateStore.GetOrCreate("pipe-reset-history-unreadable").LastProcessedSnapshot);
    }

    // Retención desactivada o en simulación: el lago conserva los snapshots y el reset va sin acuse, como antes.
    [Theory]
    [InlineData("{\"sourceSnapshotRetentionDays\": 0, \"sourceSnapshotRetentionDryRun\": false}")]
    [InlineData("{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": true}")]
    public async Task ResetAsync_without_purging_retention_needs_no_acknowledgement(string settingsJson)
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), settingsJson);
        var (service, stateStore, _, _, _) = CreateHistoryService("pipe-reset-history-safe");

        Assert.False(service.IsHistoryAtRisk());
        var result = await service.ResetAsync(AuditActor.Ui(), "pipe-reset-history-safe", truncateSql: false, acknowledgeHistoryLoss: false);

        Assert.True(result.Completed);
        Assert.Null(stateStore.GetOrCreate("pipe-reset-history-safe").LastProcessedSnapshot);
    }

    private (PipelineResetService Service, PipelineStateStore StateStore, FakeParquetArtifactService Parquet, NeverCalledSqlConnectionFactory SqlFactory, PipelineRunQueue RunQueue) CreateHistoryService(string pipelineId)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var stateStore = new PipelineStateStore(options);
        stateStore.Save(new PipelineState
        {
            PipelineId = pipelineId,
            LastProcessedSnapshot = "2026-06-08T10.00.00Z",
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase)
            {
                ["account"] = new TableState { RowCount = 100 },
            },
        });
        var parquet = new FakeParquetArtifactService(pipelineId, [new ParquetArtifact($"{pipelineId}/account.parquet", 10, null)]);
        var sqlFactory = new NeverCalledSqlConnectionFactory();
        var runQueue = new PipelineRunQueue(options);
        runQueue.TryEnqueue(pipelineId, new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));
        var settings = new SettingsStore(options);
        var service = new PipelineResetService(
            options,
            new FakePipelineService(pipelineId),
            stateStore,
            parquet,
            sqlFactory,
            new NeverCalledSqlMergeExecutor(),
            new JobService(new JobStore(options)),
            new TaskStore(options, settings),
            _audit,
            settings,
            new RunQueueService(runQueue, _audit));
        return (service, stateStore, parquet, sqlFactory, runQueue);
    }

    private sealed class FakePipelineService(string pipelineId) : IPipelineService
    {
        public IReadOnlyList<Pipeline> List() => [Get(pipelineId)!];

        public Pipeline? Get(string id) => id == pipelineId
            ? new Pipeline { Id = id, Name = "Test", SourceId = "src-1", DestinationId = "dst-1", Enabled = true }
            : null;

        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pid) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pid) => throw new NotSupportedException();
    }

    private sealed class FakeParquetArtifactService(string pipelineId, List<ParquetArtifact> artifacts, Func<Task>? onDelete = null) : IParquetArtifactService
    {
        public int DeleteCallCount { get; private set; }

        public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pid, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ParquetArtifact>>(pid == pipelineId ? artifacts : []);

        public Task<Stream?> OpenAsync(string pid, string blobPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(AuditActor actor, string pid, string blobPath, CancellationToken cancellationToken = default) =>
            DeleteUnauditedAsync(pid, blobPath, cancellationToken);

        public async Task<bool> DeleteUnauditedAsync(string pid, string blobPath, CancellationToken cancellationToken = default)
        {
            DeleteCallCount++;
            if (onDelete is not null)
            {
                await onDelete();
            }

            return true;
        }
    }

    // Simula ISqlConnectionFactory sin abrir una conexión real: basta con construir un
    // SqlConnection (no conecta hasta OpenAsync/ejecutar un comando), suficiente cuando el
    // ISqlMergeExecutor fake lanza antes de usarlo.
    private sealed class ConstructOnlySqlConnectionFactory : ISqlConnectionFactory
    {
        public Task<SqlConnection> OpenAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SqlConnection("Server=fake;Database=fake;"));

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GetSchema(string connectionId) => "dbo";
        public SqlServerVersion GetSqlVersion(string connectionId) => SqlServerVersion.SqlServer2022;
    }

    private sealed class NeverCalledSqlConnectionFactory : ISqlConnectionFactory
    {
        public bool OpenCalled { get; private set; }

        public Task<SqlConnection> OpenAsync(string connectionId, CancellationToken cancellationToken = default)
        {
            OpenCalled = true;
            throw new InvalidOperationException("No debería abrirse conexión SQL cuando truncateSql=false.");
        }

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GetSchema(string connectionId) => throw new NotSupportedException();
        public SqlServerVersion GetSqlVersion(string connectionId) => throw new NotSupportedException();
    }

    private sealed class NeverCalledSqlMergeExecutor : ISqlMergeExecutor
    {
        public Task<int> MergeEntityAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<long> CountRowsAsync(SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> DeleteOrphansAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CdmEntitySchema> EnsureTableAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> TruncateTableAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingTruncateSqlMergeExecutor : ISqlMergeExecutor
    {
        public Task<int> MergeEntityAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<long> CountRowsAsync(SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> DeleteOrphansAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CdmEntitySchema> EnsureTableAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> TruncateTableAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("simulated truncate failure (e.g. permisos insuficientes)");
    }
}
