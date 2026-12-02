using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Tablas que un job ingirió y no llegó a cargar en SQL (fallo de la tabla, cancelación, caída del
// worker): el ingest ya dio el snapshot por procesado, así que un job posterior tiene que cargarlas
// aunque no traiga filas nuevas de ellas. Cadena real ingest → SQL → conciliación (con StageRouter)
// contra un SQL Server de verdad; el lago es un doble en memoria y el parquet va al disco del portal.
public sealed class SqlPendingTablesTests : IDisposable
{
    private const string Current = "2099-01-01T00.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pendingsql-" + Guid.NewGuid().ToString("N"));
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly IOptions<AppOptions> _options;
    private readonly string _pipelineId;
    private readonly string _a;
    private readonly string _b;
    private readonly string _c;
    private readonly Lake _lake = new();
    private readonly JobService _jobs;
    private readonly PipelineStateStore _states;
    private readonly TablePauseStore _pauses;
    private readonly IngestManifestStore _manifests;
    private readonly ReportStore _reports;
    private readonly LocalParquetStore _parquet;
    private readonly PipelineService _pipelines;
    private readonly ConnectionStore _connections;
    private readonly ConnectionSecretProtector _protector;
    private readonly TaskStore _tasks;
    private DateTimeOffset _clock = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private int _snapshotMinute;
    private SwitchableMergeExecutor? _lastMerge;

    public SqlPendingTablesTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, TranslateEnums = false });
        _pipelineId = "pipe-pend-" + _suffix;
        _a = $"pend_{_suffix}_a";
        _b = $"pend_{_suffix}_b";
        _c = $"pend_{_suffix}_c";
        _jobs = new JobService(new JobStore(_options));
        _states = new PipelineStateStore(_options);
        _pauses = new TablePauseStore(_options);
        _manifests = new IngestManifestStore(_options);
        _reports = new ReportStore(_options);
        _parquet = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        _protector = new ConnectionSecretProtector(new EphemeralDataProtectionProvider());
        _connections = new ConnectionStore(_options, _protector);
        _tasks = new TaskStore(_options, new SettingsStore(_options));
        var store = new PipelineStore(_options);
        store.Save(new Pipeline { Id = _pipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _pipelines = TestPipelines.Create(_options, store, _connections, jobs: _jobs, tasks: _tasks);
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable(SqlFactAttribute.Variable) is { Length: > 0 } connStr)
        {
            try
            {
                using var conn = new SqlConnection(connStr);
                conn.Open();
                foreach (var table in new[] { _a, _b, _c })
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"IF OBJECT_ID('[dbo].[{table}]','U') IS NOT NULL DROP TABLE [dbo].[{table}];";
                    cmd.ExecuteNonQuery();
                }
            }
            catch
            {
                // La base de datos es de esta ejecución y se borra al terminar.
            }
        }

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Secuencia 1: A falla en SQL en J1; J2 solo trae filas nuevas de B. A tiene que acabar cargada
    // tras J2 y la conciliación de J2 tiene que contarla.
    [SqlFact]
    public async Task A_table_that_failed_in_sql_is_loaded_by_the_next_incremental_that_does_not_bring_it()
    {
        AddSnapshot((_a, 2), (_b, 1), (_c, 1));
        await RunAsync("job-1", failInSql: _a);
        Assert.Equal(0, await CountAsync(_a));

        AddSnapshot((_b, 1));
        var j2 = await RunAsync("job-2");

        Assert.Equal(2, await CountAsync(_a));
        Assert.Equal(2, await CountAsync(_b));
        Assert.Equal(JobStatus.Ok, j2.Status);
        var report = _reports.GetLatestReconcile(_pipelineId)!;
        Assert.Equal("job-2", report.JobId);
        var a = Assert.Single(report.Entities, e => e.Entity == _a);
        Assert.Equal(2, a.SourceRows);
        Assert.Equal(2, a.DestinationRows);
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.PendingFullMerge" && e.Message.Contains(_a) && e.Message.Contains("job-1"));
        Assert.Empty(_states.GetOrCreate(_pipelineId).PendingSql!);
    }

    // La etapa SQL cortada por la cancelación no quita ninguna entrada: todas las tablas del job
    // siguen pendientes, con su id.
    [SqlFact]
    public async Task A_cancelled_sql_stage_keeps_every_pending_entry()
    {
        AddSnapshot((_a, 1), (_b, 1), (_c, 1));
        await RunAsync("job-1", cancelInSql: _b);

        Assert.Equal(1, await CountAsync(_a));
        var pending = _states.GetOrCreate(_pipelineId).PendingSql!;
        Assert.Equal(3, pending.Count);
        Assert.All(pending.Values, owner => Assert.Equal("job-1", owner));
    }

    // Estado de una versión sin PendingSql (null) y el último job con SQL no la completó: las tablas
    // del manifest se apuntan a aquel job y se cargan desde el consolidado completo (el delta dejaría
    // fuera las filas del job que no llegó a SQL).
    [SqlFact]
    public async Task A_state_without_pending_sql_after_an_incomplete_job_loads_the_consolidated()
    {
        AddSnapshot((_a, 1));
        await RunAsync("job-0");
        AddSnapshot((_a, 1));
        await RunAsync("job-1", failInSql: _a);
        _states.Save(_states.GetOrCreate(_pipelineId) with { PendingSql = null });

        AddSnapshot((_a, 1));
        var j2 = await RunAsync("job-2");

        Assert.Equal(3, await CountAsync(_a));
        Assert.Equal((_a, MergeMode.Upsert), Assert.Single(_lastMerge!.Modes));
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.PendingFullMerge" && e.Message.Contains("job-1"));
        Assert.Empty(_states.GetOrCreate(_pipelineId).PendingSql!);
    }

    // Estado sin PendingSql y el último job completó SQL: las tablas son de este job y usan su delta.
    [SqlFact]
    public async Task A_state_without_pending_sql_after_a_complete_job_uses_the_delta()
    {
        AddSnapshot((_a, 1));
        await RunAsync("job-0");
        _states.Save(_states.GetOrCreate(_pipelineId) with { PendingSql = null });

        AddSnapshot((_a, 1));
        await RunAsync("job-1");

        Assert.Equal(2, await CountAsync(_a));
        Assert.Equal((_a, MergeMode.UpsertNewer), Assert.Single(_lastMerge!.Modes));
        Assert.Empty(_states.GetOrCreate(_pipelineId).PendingSql!);
    }

    // Una tabla pendiente en pausa no se carga y sigue pendiente.
    [SqlFact]
    public async Task A_paused_pending_table_is_skipped_and_kept()
    {
        AddSnapshot((_a, 2), (_b, 1));
        await RunAsync("job-1", failInSql: _a);
        _pauses.SetPaused(_pipelineId, _a, true);

        AddSnapshot((_b, 1));
        var j2 = await RunAsync("job-2");

        Assert.Equal(0, await CountAsync(_a));
        Assert.Equal(JobStatus.Ok, j2.Status);
        Assert.Equal(new Dictionary<string, string> { [_a] = "job-1" }, _states.GetOrCreate(_pipelineId).PendingSql);
        Assert.DoesNotContain(_manifests.Load(_pipelineId, "job-2")!.Entities, e => e.Entity == _a);
    }

    // Una tabla pendiente que ya no está en el estado (la archivó un restore, o hubo reset) deja de
    // estar pendiente sin cargarse ni dar error.
    [SqlFact]
    public async Task A_pending_table_no_longer_in_the_state_is_dropped_without_loading()
    {
        AddSnapshot((_a, 2), (_b, 1));
        await RunAsync("job-1", failInSql: _a);
        var state = _states.GetOrCreate(_pipelineId);
        _states.Save(state with { Tables = state.Tables.Where(t => t.Key != _a).ToDictionary(t => t.Key, t => t.Value, StringComparer.OrdinalIgnoreCase) });

        var j2 = await RunAsync("job-2");

        Assert.Equal(0, await CountAsync(_a));
        Assert.Equal(JobStatus.Ok, j2.Status);
        Assert.DoesNotContain(j2.Events, e => e.Level == EventLevel.Error);
        Assert.Empty(_states.GetOrCreate(_pipelineId).PendingSql!);
    }

    // Otra tabla pendiente no hace que una sana se recargue entera: B, que es de este job, usa su
    // delta; A, pendiente de J1, se carga desde el consolidado.
    [SqlFact]
    public async Task A_healthy_table_keeps_using_its_delta_while_another_is_pending()
    {
        AddSnapshot((_a, 1), (_b, 1));
        await RunAsync("job-0");
        AddSnapshot((_a, 1), (_b, 1));
        await RunAsync("job-1", failInSql: _a);

        AddSnapshot((_b, 1));
        await RunAsync("job-2");

        Assert.Equal(2, await CountAsync(_a));
        Assert.Equal(3, await CountAsync(_b));
        Assert.Contains((_b, MergeMode.UpsertNewer), _lastMerge!.Modes);
        Assert.Contains((_a, MergeMode.Upsert), _lastMerge.Modes);
        Assert.DoesNotContain((_b, MergeMode.Upsert), _lastMerge.Modes);
    }

    // Un job solo de SQL (re-sync de una tabla) no recoge las demás pendientes, pero la que carga deja
    // de estarlo; y un PendingSql null no pasa a vacío.
    [SqlFact]
    public async Task A_single_table_resync_clears_only_its_table_and_keeps_a_null_pending_sql()
    {
        AddSnapshot((_a, 1), (_b, 1), (_c, 1));
        await RunAsync("job-1", failInSql: _a);
        _states.Update(_pipelineId, s => s with { PendingSql = new Dictionary<string, string> { [_a] = "job-1", [_c] = "job-1" } });

        await ResyncAsync("job-resync-1", _a);

        Assert.Equal(1, await CountAsync(_a));
        Assert.Equal(new Dictionary<string, string> { [_c] = "job-1" }, _states.GetOrCreate(_pipelineId).PendingSql);

        _states.Update(_pipelineId, s => s with { PendingSql = null });
        await ResyncAsync("job-resync-2", _b);

        Assert.Null(_states.GetOrCreate(_pipelineId).PendingSql);
    }

    // Una recarga desde parquet en la que falla una tabla la deja pendiente de SQL con su id, y el
    // Incremental siguiente, que no la trae en su manifest, la carga desde el consolidado.
    [SqlFact]
    public async Task A_table_that_fails_in_a_reload_is_loaded_by_the_next_incremental()
    {
        AddSnapshot((_a, 2), (_b, 1));
        await RunAsync("job-0");

        await SqlOnlyAsync("job-reload", JobType.ReloadFromParquet, [_a, _b], failInSql: _a);

        Assert.Equal(new Dictionary<string, string> { [_a] = "job-reload" }, _states.GetOrCreate(_pipelineId).PendingSql);

        AddSnapshot((_b, 1));
        var j2 = await RunAsync("job-2");

        Assert.Contains((_a, MergeMode.Upsert), _lastMerge!.Modes);
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.PendingFullMerge" && e.Message.Contains("job-reload"));
        Assert.Equal(2, await CountAsync(_a));
        Assert.Empty(_states.GetOrCreate(_pipelineId).PendingSql!);
    }

    // Un re-sync de una tabla que falla la deja pendiente de SQL con su id.
    [SqlFact]
    public async Task A_table_that_fails_in_a_resync_is_left_pending()
    {
        AddSnapshot((_a, 1), (_b, 1));
        await RunAsync("job-0");

        await SqlOnlyAsync("job-resync", JobType.ResyncTable, [_a], failInSql: _a);

        Assert.Equal(new Dictionary<string, string> { [_a] = "job-resync" }, _states.GetOrCreate(_pipelineId).PendingSql);
    }

    // Con PendingSql null (estado de una versión sin el campo), una recarga que falla lo deja null: la
    // regla antigua del ingest cubre ese caso.
    [SqlFact]
    public async Task A_failed_reload_keeps_a_null_pending_sql()
    {
        AddSnapshot((_a, 1), (_b, 1));
        await RunAsync("job-0");
        _states.Update(_pipelineId, s => s with { PendingSql = null });

        await SqlOnlyAsync("job-reload", JobType.ReloadFromParquet, [_a, _b], failInSql: _a);

        Assert.Null(_states.GetOrCreate(_pipelineId).PendingSql);
    }

    // Lo que encola OrchestrationService para un re-sync en modo Reload: manifest sintético y la etapa SQL.
    private Task ResyncAsync(string jobId, string entity) => SqlOnlyAsync(jobId, JobType.ResyncTable, [entity]);

    // Un job que arranca en SQL (re-sync en modo Reload o recarga desde parquet): manifest sintético con
    // esas tablas y la etapa SQL, como lo encola OrchestrationService.
    private async Task SqlOnlyAsync(string jobId, JobType type, string[] entities, string? failInSql = null)
    {
        _clock = _clock.AddHours(1);
        _manifests.Save(new IngestManifest
        {
            JobId = jobId,
            PipelineId = _pipelineId,
            Entities = [.. entities.Select(e => IngestManifestStore.ConsolidatedEntry(_pipelineId, e))],
        });
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = _pipelineId,
            Type = type,
            Status = JobStatus.Running,
            StartedAt = _clock,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "skipped", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        using var cts = new CancellationTokenSource();
        _lastMerge = new SwitchableMergeExecutor(failInSql, null, cts);
        var payload = type == JobType.ResyncTable
            ? new Dictionary<string, object?> { ["entity"] = string.Join(",", entities), ["resyncMode"] = nameof(ResyncMode.Reload) }
            : new Dictionary<string, object?>();
        await CreateSql(_lastMerge).ExecuteAsync(new PipelineTask
        {
            Id = $"task-{jobId}-sql",
            JobId = jobId,
            PipelineId = _pipelineId,
            Stage = PipelineStage.Sql,
            Payload = payload,
        });
        Assert.Equal(failInSql is null ? "done" : "error", _jobs.Get(jobId)!.StageStatus["sql"]);
        Close(jobId, failInSql is null ? JobStatus.Ok : _jobs.Get(jobId)!.Status);
    }

    // Secuencia 2: tras J1, "Ejecutar" sin snapshots nuevos carga la tabla pendiente en vez de cerrar
    // la etapa SQL sin hacer nada.
    [SqlFact]
    public async Task Run_without_new_snapshots_loads_the_table_left_pending()
    {
        AddSnapshot((_a, 2), (_b, 1));
        await RunAsync("job-1", failInSql: _a);

        var j2 = await RunAsync("job-2");

        Assert.Equal(2, await CountAsync(_a));
        Assert.Equal(JobStatus.Ok, j2.Status);
        Assert.Equal("done", j2.StageStatus["sql"]);
        Assert.Contains(_reports.GetLatestReconcile(_pipelineId)!.Entities, e => e.Entity == _a && e.DestinationRows == 2);
    }

    // Secuencia 3: la etapa SQL de J1 se corta (cancelación del job durante el MERGE de A, o el worker
    // cae entre el ingest y el encolado de SQL y el vigilante cierra el job). J2 trae solo B y tiene
    // que cargar también A y C.
    [SqlFact]
    public Task Tables_left_by_a_cancelled_sql_stage_are_loaded_by_the_next_job() => CutSqlStageAsync(cancelled: true);

    [SqlFact]
    public Task Tables_left_by_a_worker_that_died_before_sql_are_loaded_by_the_next_job() => CutSqlStageAsync(cancelled: false);

    private async Task CutSqlStageAsync(bool cancelled)
    {
        AddSnapshot((_a, 2), (_b, 1), (_c, 1));
        if (cancelled)
        {
            await RunAsync("job-1", cancelInSql: _a);
        }
        else
        {
            await RunAsync("job-1", ingestOnly: true);
        }

        Assert.Equal(0, await CountAsync(_c));

        AddSnapshot((_b, 1));
        var j2 = await RunAsync("job-2");

        Assert.Equal(2, await CountAsync(_a));
        Assert.Equal(2, await CountAsync(_b));
        Assert.Equal(1, await CountAsync(_c));
        Assert.Equal(JobStatus.Ok, j2.Status);
    }

    // ---- Ayudantes ----

    // Un snapshot cerrado nuevo con N filas nuevas por tabla.
    private void AddSnapshot(params (string Entity, int Rows)[] rows)
    {
        _snapshotMinute++;
        var name = $"2026-06-08T10.{_snapshotMinute:D2}.00Z";
        var at = new DateTimeOffset(2026, 6, 8, 10, _snapshotMinute, 0, TimeSpan.Zero);
        _lake.Add(name, rows.ToDictionary(r => r.Entity, r => Enumerable.Range(0, r.Rows).Select(_ => (Guid.NewGuid(), at)).ToList()));
    }

    // Un Incremental de punta a punta como lo encadena el worker: ingest, StageRouter, SQL, StageRouter,
    // conciliación, StageRouter. failInSql hace fallar esa tabla en SQL; cancelInSql cancela el job
    // durante su MERGE (como el latido al ver el job cancelado); ingestOnly simula que el worker cae
    // tras el ingest y el vigilante cierra el job en Error.
    private async Task<Job> RunAsync(string jobId, string? failInSql = null, string? cancelInSql = null, bool ingestOnly = false)
    {
        _clock = _clock.AddHours(1);
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = _pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            StartedAt = _clock,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        var router = new StageRouter(_tasks, _jobs);
        var ingestTask = NewTask(jobId, PipelineStage.Ingest);
        await CreateIngest().ExecuteAsync(ingestTask);
        await router.RouteCompletedTaskAsync(ingestTask);

        if (ingestOnly)
        {
            Close(jobId, JobStatus.Error);
            return _jobs.Get(jobId)!;
        }

        Assert.Equal(PipelineStage.Sql, _jobs.Get(jobId)!.CurrentStage);
        using var cts = new CancellationTokenSource();
        var merge = new SwitchableMergeExecutor(failInSql, cancelInSql, cts);
        _lastMerge = merge;
        var sqlTask = NewTask(jobId, PipelineStage.Sql);
        try
        {
            await CreateSql(merge).ExecuteAsync(sqlTask, cts.Token);
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            Close(jobId, JobStatus.Cancelled);
            return _jobs.Get(jobId)!;
        }

        await router.RouteCompletedTaskAsync(sqlTask);
        if (_jobs.Get(jobId)!.FinishedAt is null)
        {
            var reconcileTask = NewTask(jobId, PipelineStage.Reconcile);
            await CreateReconcile(merge).ExecuteAsync(reconcileTask);
            await router.RouteCompletedTaskAsync(reconcileTask);
        }

        return _jobs.Get(jobId)!;
    }

    private void Close(string jobId, JobStatus status)
    {
        var job = _jobs.Get(jobId)!;
        _jobs.Update(jobId, job with { Status = status, CurrentStage = null, FinishedAt = _clock.AddMinutes(30) });
    }

    private PipelineTask NewTask(string jobId, PipelineStage stage) =>
        new() { Id = $"task-{jobId}-{stage}", JobId = jobId, PipelineId = _pipelineId, Stage = stage };

    private IngestExecutor CreateIngest() => new(
        _jobs, _pipelines, _states, _pauses, new LakeFactory(_lake, _parquet), _manifests, _options, NullLogger<IngestExecutor>.Instance);

    private SqlExecutor CreateSql(ISqlMergeExecutor merge) => new(
        _jobs, _pipelines, _manifests, SqlFactory(), merge, new LakeFactory(_lake, _parquet), Alerts(), _options,
        NullLogger<SqlExecutor>.Instance, stateStore: _states, pauses: _pauses);

    private ReconcileExecutor CreateReconcile(ISqlMergeExecutor merge) => new(
        _jobs, _pipelines, new ReconcileService(new SettingsStore(_options), _reports), _manifests,
        new LakeFactory(_lake, _parquet), SqlFactory(), merge, Alerts());

    private SqlConnectionFactory SqlFactory()
    {
        if (_connections.GetById("dst-1") is null)
        {
            _connections.Save(new Connection
            {
                Id = "dst-1",
                Name = "SQL",
                Role = ConnectionRole.Destination,
                Type = "sqlserver",
                Config = SqlTestConnections.Fields(SqlFactAttribute.RequireConnectionString()),
            });
        }

        return new SqlConnectionFactory(new ConnectionResolver(_connections, _protector));
    }

    private AlertService Alerts() =>
        new(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new OkHttpClientFactory());

    // Filas de la tabla en SQL (0 si no existe).
    private static async Task<long> CountAsync(string table)
    {
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"IF OBJECT_ID('[dbo].[{table}]','U') IS NULL SELECT CAST(0 AS BIGINT) ELSE SELECT COUNT_BIG(1) FROM [dbo].[{table}];";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // El MERGE real de SqlMergeExecutor; una tabla puede fallar o cancelar el job en su MERGE.
    private sealed class SwitchableMergeExecutor(string? failEntity, string? cancelEntity, CancellationTokenSource cancel) : ISqlMergeExecutor
    {
        private readonly ISqlMergeExecutor _inner = new SqlMergeExecutor();

        private void Gate(string entity, CancellationToken cancellationToken)
        {
            if (entity == failEntity)
            {
                throw new InvalidOperationException("simulated SQL failure");
            }

            if (entity == cancelEntity)
            {
                cancel.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        public Task<int> MergeEntityAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default)
        {
            Gate(entity, cancellationToken);
            return _inner.MergeEntityAsync(connection, schema, entity, cdmSchema, rows, sqlVersion, cancellationToken);
        }

        public Task<int> MergeEntityAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion, MergeMode mode, CancellationToken cancellationToken = default)
        {
            Gate(entity, cancellationToken);
            Modes.Add((entity, mode));
            return _inner.MergeEntityAsync(connection, schema, entity, cdmSchema, rows, sqlVersion, mode, cancellationToken);
        }

        public List<(string Entity, MergeMode Mode)> Modes { get; } = [];

        public Task<long> CountRowsAsync(SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            _inner.CountRowsAsync(connection, schema, entity, sqlVersion, cancellationToken);

        public Task<bool> HasRowsAsync(SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            _inner.HasRowsAsync(connection, schema, entity, sqlVersion, cancellationToken);

        public Task<int> DeleteOrphansAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            _inner.DeleteOrphansAsync(connection, schema, entity, cdmSchema, sourceKeys, sqlVersion, cancellationToken);

        public ISourceKeySink CreateSourceKeySink(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion) =>
            _inner.CreateSourceKeySink(connection, schema, entity, cdmSchema, sqlVersion);

        public Task<int> DeleteKeysAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> keys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            _inner.DeleteKeysAsync(connection, schema, entity, cdmSchema, keys, sqlVersion, cancellationToken);

        public Task<CdmEntitySchema> EnsureTableAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            _inner.EnsureTableAsync(connection, schema, entity, cdmSchema, sqlVersion, cancellationToken);

        public Task<bool> TruncateTableAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            _inner.TruncateTableAsync(connection, schema, entity, cancellationToken);

        public Task<bool> EnsureUniqueIdIndexAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            _inner.EnsureUniqueIdIndexAsync(connection, schema, entity, cancellationToken);

        public Task<IReadOnlySet<string>> GetColumnsAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            _inner.GetColumnsAsync(connection, schema, entity, cancellationToken);

        public IAsyncEnumerable<object?[]> ReadRowsAsync(SqlConnection connection, string schema, string entity, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            _inner.ReadRowsAsync(connection, schema, entity, columns, cancellationToken);
    }

    // Lago de Synapse Link en memoria: snapshots cerrados (en orden) con las filas de cada tabla.
    private sealed class Lake : IAdlsClient
    {
        private readonly SortedDictionary<string, Dictionary<string, List<(Guid Id, DateTimeOffset At)>>> _snapshots = new(StringComparer.Ordinal);

        public void Add(string snapshot, Dictionary<string, List<(Guid Id, DateTimeOffset At)>> rows) => _snapshots[snapshot] = rows;

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. _snapshots.Keys, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(_snapshots.TryGetValue(snapshot, out var rows) ? [.. rows.Keys] : []);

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
            foreach (var (id, at) in _snapshots[snapshot].GetValueOrDefault(entity) ?? [])
            {
                yield return $"{id},{at:yyyy-MM-ddTHH:mm:ssZ}";
            }
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class LakeFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    private sealed class OkHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OkHandler());

        private sealed class OkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
