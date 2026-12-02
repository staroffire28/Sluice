using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.DataProtection;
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

// El ingest, al registrar, deja las tablas de su manifest pendientes de SQL (PipelineState.PendingSql)
// con su id. Un estado de una versión sin el campo (null) se convierte con la regla que antes aplicaba
// la etapa SQL: si el último job terminado con etapa SQL no la completó, las tablas se apuntan a él.
public sealed class IngestExecutorPendingSqlTests : IDisposable
{
    private const string PipelineId = "pipe-pendsql";
    private const string JobId = "job-pendsql";
    private const string S1 = "2026-06-08T10.00.00Z";
    private const string S2 = "2026-06-08T11.00.00Z";
    private const string S3 = "2026-06-08T11.30.00Z";
    private const string Current = "2026-06-08T12.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-pendsql-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly PipelineStateStore _states;

    public IngestExecutorPendingSqlTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _jobs = new JobService(new JobStore(_options));
        _states = new PipelineStateStore(_options);
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Without_previous_jobs_the_tables_are_left_pending_with_this_job()
    {
        await RunAsync(pendingSql: null);

        Assert.Equal(new Dictionary<string, string> { ["acct"] = JobId, ["other"] = JobId }, Pending());
    }

    [Fact]
    public async Task A_state_without_the_field_after_a_job_whose_sql_did_not_finish_points_the_tables_to_that_job()
    {
        Finished("job-prev", JobType.Incremental, sql: "error", hoursAgo: 2);

        await RunAsync(pendingSql: null);

        Assert.Equal(new Dictionary<string, string> { ["acct"] = "job-prev", ["other"] = "job-prev" }, Pending());
    }

    [Fact]
    public async Task A_state_without_the_field_after_a_complete_job_points_the_tables_to_this_job()
    {
        Finished("job-prev", JobType.Incremental, sql: "done", hoursAgo: 2);

        await RunAsync(pendingSql: null);

        Assert.Equal(new Dictionary<string, string> { ["acct"] = JobId, ["other"] = JobId }, Pending());
    }

    // El job más reciente no pasó por SQL (etapa saltada): no cuenta, y manda el anterior.
    [Fact]
    public async Task A_newer_job_that_skipped_sql_does_not_hide_an_older_unfinished_sql_stage()
    {
        Finished("job-prev", JobType.Incremental, sql: "error", hoursAgo: 3);
        Finished("job-skipped", JobType.Incremental, sql: "skipped", hoursAgo: 1);

        await RunAsync(pendingSql: null);

        Assert.Equal("job-prev", Pending()["acct"]);
    }

    // Un re-sync de UNA tabla terminado después no repara lo que el Incremental anterior dejó sin
    // cargar en las demás: no cuenta como "SQL completado" del pipeline.
    [Fact]
    public async Task A_later_single_table_resync_does_not_hide_an_unfinished_sql_stage()
    {
        Finished("job-prev", JobType.Incremental, sql: "error", hoursAgo: 3);
        Finished("job-resync", JobType.ResyncTable, sql: "done", hoursAgo: 1);

        await RunAsync(pendingSql: null);

        Assert.Equal("job-prev", Pending()["acct"]);
    }

    // Con muchos jobs terminados, saber si el último completó SQL lee solo el job.json más reciente.
    [Fact]
    public async Task Converting_the_state_reads_only_the_newest_finished_job()
    {
        for (var i = 1; i <= 30; i++)
        {
            Finished($"job-prev-{i:D2}", JobType.Incremental, sql: "done", hoursAgo: i);
        }

        var counting = new CountingJobService(_jobs);
        await RunAsync(pendingSql: null, jobs: counting);

        Assert.Equal(["job-prev-01"], counting.LoadedPrevious);
        Assert.Equal(JobId, Pending()["acct"]);
    }

    // Con el campo ya presente no se mira el historial: una tabla que ya estaba pendiente conserva su
    // entrada (la más antigua manda) y las demás se apuntan a este job.
    [Fact]
    public async Task An_existing_entry_is_kept_and_the_new_tables_get_this_job()
    {
        Finished("job-prev", JobType.Incremental, sql: "error", hoursAgo: 2);

        await RunAsync(pendingSql: new Dictionary<string, string> { ["acct"] = "job-old", ["gone"] = "job-old" });

        Assert.Equal(new Dictionary<string, string> { ["acct"] = "job-old", ["gone"] = "job-old", ["other"] = JobId }, Pending());
    }

    // Estado sin el campo y un ingest que procesa un snapshot sin tablas que registrar: el campo sigue
    // sin estar (null), sin evaluar la regla antigua. El siguiente ingest con tablas la evalúa y las
    // apunta al job anterior que no completó SQL.
    [Fact]
    public async Task A_state_without_the_field_keeps_it_null_after_an_ingest_without_tables()
    {
        Finished("job-prev", JobType.Incremental, sql: "error", hoursAgo: 2);
        var client = new OneSnapshotClient { EntitiesOf = s => s == S2 ? [] : ["acct", "other"] };

        await RunAsync(pendingSql: null, client: client);

        Assert.Null(_states.GetOrCreate(PipelineId).PendingSql);

        client.Snapshots.Add(S3);
        await RunAsync(pendingSql: null, client: client, jobId: "job-next", seedState: false, processedUpTo: S3);

        Assert.Equal(new Dictionary<string, string> { ["acct"] = "job-prev", ["other"] = "job-prev" }, Pending());
    }

    // La marca de columnas de una tabla (TableState, la pone la etapa SQL) sobrevive al ingest que
    // vuelve a registrar la tabla: es de la tabla SQL, y solo la etapa SQL la recalcula.
    [Fact]
    public async Task A_new_ingest_of_a_table_keeps_its_column_mark()
    {
        var client = new OneSnapshotClient();
        await RunAsync(pendingSql: null, client: client);
        _states.Update(PipelineId, s => s with
        {
            Tables = new Dictionary<string, TableState>(s.Tables, StringComparer.OrdinalIgnoreCase)
            {
                ["acct"] = s.Tables["acct"] with
                {
                    TypeMismatches = [new ColumnTypeMismatch("Qty", "INT", "DECIMAL(38,6)")],
                    ColumnsNotInSource = ["Vanished"],
                },
            },
        });

        client.Snapshots.Add(S3);
        await RunAsync(pendingSql: null, client: client, jobId: "job-next", seedState: false, processedUpTo: S3);

        var acct = _states.GetOrCreate(PipelineId).Tables["acct"];
        Assert.Equal(S3, acct.LastSnapshot);
        Assert.Equal([new ColumnTypeMismatch("Qty", "INT", "DECIMAL(38,6)")], acct.TypeMismatches!);
        Assert.Equal(["Vanished"], acct.ColumnsNotInSource!);
        Assert.Null(_states.GetOrCreate(PipelineId).Tables["other"].TypeMismatches);
    }

    private Dictionary<string, string> Pending() => _states.GetOrCreate(PipelineId).PendingSql!;

    private void Finished(string id, JobType type, string sql, int hoursAgo) => _jobs.Create(new Job
    {
        Id = id,
        PipelineId = PipelineId,
        Type = type,
        Status = sql == "done" ? JobStatus.Ok : JobStatus.Partial,
        StartedAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo - 1),
        FinishedAt = DateTimeOffset.UtcNow.AddHours(-hoursAgo),
        StageStatus = new Dictionary<string, string> { ["ingest"] = type == JobType.ResyncTable ? "skipped" : "done", ["sql"] = sql, ["reconcile"] = "done" },
    });

    private async Task RunAsync(
        Dictionary<string, string>? pendingSql, IJobService? jobs = null, OneSnapshotClient? client = null, string jobId = JobId, bool seedState = true, string processedUpTo = S2)
    {
        if (seedState)
        {
            _states.Save(new PipelineState { PipelineId = PipelineId, LastProcessedSnapshot = S1, PendingSql = pendingSql });
        }

        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var connections = new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            jobs ?? _jobs,
            TestPipelines.Create(_options, new PipelineStore(_options), connections),
            _states,
            new TablePauseStore(_options),
            new FakeAdlsFactory(client ?? new OneSnapshotClient(), new LocalParquetStore(Path.Combine(_dataDir, "parquet"))),
            new IngestManifestStore(_options),
            _options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask { Id = $"task-{jobId}-ingest", JobId = jobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        Assert.Equal(processedUpTo, _states.GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    // Anota qué jobs previos (distintos del que ingiere) se leen enteros, por List o por Get.
    private sealed class CountingJobService(IJobService inner) : IJobService
    {
        public List<string> LoadedPrevious { get; } = [];

        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null)
        {
            var jobs = inner.List(page, pageSize, pipelineId, status, range);
            LoadedPrevious.AddRange(jobs.Select(j => j.Id).Where(id => id != JobId));
            return jobs;
        }

        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => inner.Count(pipelineId, status, range);

        public IReadOnlyList<Job> ListRunning() => inner.ListRunning();

        public IReadOnlyList<JobIndexEntry> ListIndex(string pipelineId) => inner.ListIndex(pipelineId);

        public Job? Get(string id)
        {
            if (id != JobId)
            {
                LoadedPrevious.Add(id);
            }

            return inner.Get(id);
        }

        public Job Create(Job job) => inner.Create(job);

        public Job? Update(string id, Job job) => inner.Update(id, job);

        public void AppendEvent(string jobId, EventLevel level, string message) => inner.AppendEvent(jobId, level, message);

        public void AppendEvent(string jobId, EventLevel level, string message, string? code) => inner.AppendEvent(jobId, level, message, code);
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // S1 ya procesado; S2 cerrado con una fila de acct y otra de other. Los snapshots y las tablas de
    // cada uno se pueden cambiar entre jobs.
    private sealed class OneSnapshotClient : IAdlsClient
    {
        public List<string> Snapshots { get; } = [S1, S2];

        public Func<string, string[]> EntitiesOf { get; init; } = _ => ["acct", "other"];

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. Snapshots, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(EntitiesOf(snapshot));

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
            yield return "11111111-1111-1111-1111-111111111111,2026-06-08T11:00:00Z";
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
