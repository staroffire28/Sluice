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

// Una tabla pausada se salta en los snapshots que el pipeline procesa mientras tanto. Al reanudarla,
// el ingest le lee esos snapshots (solo a ella) y su consolidado y su delta traen los cambios del
// tiempo en pausa. Si el lago ya no los tiene, el job queda Partial y lo dice.
public sealed class IngestExecutorBackfillTests : IDisposable
{
    private const string PipelineId = "pipe-backfill";
    private const string Paused = "acct";
    private const string Other = "other";
    private const string S10 = "2026-06-08T10.00.00Z";
    private const string S11 = "2026-06-08T11.00.00Z";
    private const string S12 = "2026-06-08T12.00.00Z";
    private const string S13 = "2026-06-08T13.00.00Z";
    private const string S14 = "2026-06-08T14.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-backfill-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly TablePauseStore _pauses;
    private readonly LocalParquetStore _portal;
    private readonly IngestManifestStore _manifests;
    private readonly LakeClient _lake = new();
    private int _jobCount;

    public IngestExecutorBackfillTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _jobs = new JobService(new JobStore(_options));
        _pauses = new TablePauseStore(_options);
        _portal = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        _manifests = new IngestManifestStore(_options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Pausa en S10, el pipeline procesa S11–S13 sin la tabla y se reanuda: el siguiente job (S14) deja
    // en su consolidado las filas de S11–S13, y el delta para SQL también las trae.
    [Fact]
    public async Task A_resumed_table_reads_the_snapshots_it_skipped_while_paused()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);

        var job = await RunAsync();

        Assert.Equal(JobStatus.Running, _jobs.Get(job)!.Status);
        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Paused));
        var entry = Assert.Single(_manifests.Load(PipelineId, job)!.Entities, e => e.Entity == Paused);
        Assert.True(entry.HasDelta);
        Assert.Equal([S11, S12, S13, S14], await DeltaSnapshotsAsync(job, Paused));
        Assert.Empty(new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill);
    }

    // Reanudar sin snapshots nuevos en el lago: el ingest no sale por "sin datos nuevos", lee lo que
    // la tabla se saltó.
    [Fact]
    public async Task A_resumed_table_is_backfilled_even_without_new_snapshots()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);

        await RunAsync();

        Assert.Equal([S10, S11, S12, S13], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Equal(S13, new PipelineStateStore(_options).GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    // Mientras sigue en pausa, la tabla guarda desde qué snapshot se la salta (y no se backfillea).
    [Fact]
    public async Task A_paused_table_records_the_first_snapshot_it_skipped()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _lake.Add(S14);

        await RunAsync();

        Assert.Equal(S11, new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill[Paused]);
        Assert.Equal([S10], await ConsolidatedSnapshotsAsync(Paused));
    }

    // La retención (o alguien) ya borró el primer snapshot que la tabla se saltó: sus cambios no se
    // pueden recuperar. Se backfillea lo que queda, el job queda Partial con el aviso y el pendiente se
    // olvida, para que el siguiente job no vuelva a quedar Partial por lo mismo.
    [Fact]
    public async Task A_backfill_whose_first_skipped_snapshot_is_gone_ends_partial_and_says_so()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Remove(S10);
        _lake.Remove(S11);

        var job = await RunAsync();

        var done = _jobs.Get(job)!;
        Assert.Equal(JobStatus.Partial, done.Status);
        var warning = Assert.Single(done.Events, e => e.MessageKey == "Event.Ingest.BackfillSnapshotsMissing");
        Assert.Equal(EventLevel.Warning, warning.Level);
        Assert.Equal([S10, S12, S13], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Empty(new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill);
    }

    // acct se pausa tras S12 y se salta S13; se restaura el punto S10 con la tabla aún en pausa. El
    // siguiente ingest vuelve a procesar S11–S13 y la marca en S11, así que al reanudarla se leen
    // todos los que se saltó tras el restore (no solo desde S13).
    [Fact]
    public async Task After_restoring_an_earlier_point_a_resumed_table_reads_every_snapshot_it_skipped()
    {
        _lake.Add(S10);
        await RunAsync();
        _lake.Add(S11);
        _lake.Add(S12);
        await RunAsync();
        _pauses.SetPaused(PipelineId, Paused, true);
        _lake.Add(S13);
        await RunAsync();
        Assert.Equal(S13, new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill[Paused]);

        // Los ingest de la prueba quedan en Running: se cierran para que el restore no los vea en curso.
        foreach (var job in _jobs.List())
        {
            _jobs.Update(job.Id, job with { Status = JobStatus.Ok });
        }

        await RestoreAsync(S10);
        Assert.Equal([S10], await ConsolidatedSnapshotsAsync(Paused));

        await RunAsync();
        Assert.Equal(S11, new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill[Paused]);

        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);
        await RunAsync();

        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Paused));
    }

    // acct se salta S11–S13 en pausa; al reanudarla, el job de S14 le lee S11–S14 y archiva su
    // consolidado de antes de la pausa (datos de S10) con la etiqueta S13. Restaurar S13 lo devuelve y
    // el pipeline queda en S13: sin la marca de entonces, el siguiente ingest solo leería S14 y los
    // cambios de S11–S13 no volverían nunca.
    [Fact]
    public async Task After_restoring_a_point_whose_table_was_still_paused_the_next_ingest_reads_what_it_had_skipped()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);
        await RunAsync();
        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Paused));

        foreach (var job in _jobs.List())
        {
            _jobs.Update(job.Id, job with { Status = JobStatus.Ok });
        }

        await RestoreAsync(S13);
        Assert.Equal([S10], await ConsolidatedSnapshotsAsync(Paused));

        await RunAsync();

        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Other));
        Assert.Empty(new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill);
    }

    // El job que reescribe el consolidado de la tabla reanudada archiva el anterior con la marca que
    // tenía (S11, el primer snapshot que se saltó); el de la otra tabla, sin marca.
    [Fact]
    public async Task The_version_archived_when_a_resumed_table_is_rewritten_keeps_its_backfill_mark()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);

        await RunAsync();

        var versions = await ParquetVersions.ListAllAsync(_portal, PipelineId);
        var paused = Assert.Single(versions[Paused]);
        Assert.Equal(S11, paused.PendingBackfill);
        Assert.Equal(S13, paused.PipelineSnapshot);
        Assert.All(versions[Other], v => Assert.Null(v.PendingBackfill));
    }

    // acct trae datos de S10–S11 y se salta S12–S13 en pausa (marca S12). Restaurar S10 quita la marca
    // y archiva su consolidado con la etiqueta S13; restaurar luego S13 lo devuelve. Esa versión tiene
    // que llevar la marca que la tabla tenía antes de rebobinar: si no, el pipeline queda en S13, acct
    // sin marca y al reanudarla los cambios de S12–S13 no vuelven nunca.
    [Fact]
    public async Task Restoring_back_the_point_a_restore_left_brings_back_the_backfill_mark_of_a_paused_table()
    {
        _lake.Add(S10);
        await RunAsync();
        _lake.Add(S11);
        await RunAsync();
        _pauses.SetPaused(PipelineId, Paused, true);
        _lake.Add(S12);
        _lake.Add(S13);
        await RunAsync();
        Assert.Equal(S12, new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingBackfill[Paused]);
        CloseJobs();

        await RestoreAsync(S10);
        Assert.Equal([S10], await ConsolidatedSnapshotsAsync(Paused));
        CloseJobs();

        await RestoreAsync(S13);
        Assert.Equal([S10, S11], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Equal(S13, new PipelineStateStore(_options).GetOrCreate(PipelineId).LastProcessedSnapshot);

        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);
        await RunAsync();

        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Other));
    }

    // Los ingest de la prueba y los re-sync del restore quedan abiertos: se cierran para que el
    // siguiente restore no los vea en curso.
    private void CloseJobs()
    {
        foreach (var job in _jobs.List())
        {
            _jobs.Update(job.Id, job with { Status = JobStatus.Ok });
        }
    }

    private Task RestoreAsync(string snapshot)
    {
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var pipelines = TestPipelines.Create(_options, new PipelineStore(_options), connections);
        var tasks = new TaskStore(_options, new SettingsStore(_options));
        var audit = new RecordingAuditLog();
        var artifacts = new ParquetArtifactService(pipelines, new FakeAdlsFactory(_lake, _portal), audit, _options, _jobs, tasks);
        var orchestration = new OrchestrationService(
            _options, pipelines, _jobs, tasks, new WorkerRegistry(_options), _manifests,
            new ReportStore(_options), artifacts, audit, new PipelineStateStore(_options));
        return orchestration.RestorePointAsync(Sluice.Portal.Services.Logging.AuditActor.Ui(), PipelineId, snapshot);
    }

    // La consolidación de la tabla reanudada falla (su consolidado está corrupto): no para a la otra, y
    // la reanudada sigue pendiente de backfill desde el mismo snapshot para que el siguiente job lo
    // reintente.
    [Fact]
    public async Task A_resumed_table_whose_consolidation_fails_keeps_its_backfill_mark()
    {
        await PauseAtS10AndProcessS11ToS13Async();
        _pauses.SetPaused(PipelineId, Paused, false);
        _lake.Add(S14);
        await _portal.UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Paused), new MemoryStream([1, 2, 3]));

        var job = await RunAsync();

        var done = _jobs.Get(job)!;
        Assert.Equal(JobStatus.Partial, done.Status);
        Assert.Equal("error", done.Entities.Single(e => e.Entity == Paused).Status);
        Assert.Equal(Other, Assert.Single(_manifests.Load(PipelineId, job)!.Entities).Entity);
        Assert.Equal([S10, S11, S12, S13, S14], await ConsolidatedSnapshotsAsync(Other));
        var state = new PipelineStateStore(_options).GetOrCreate(PipelineId);
        Assert.Equal(S11, state.PendingBackfill[Paused]);
        Assert.Equal(S13, state.LastProcessedSnapshot);
    }

    // Job 1 procesa S10 con las dos tablas; se pausa acct y el job 2 procesa S11–S13 solo con other.
    private async Task PauseAtS10AndProcessS11ToS13Async()
    {
        _lake.Add(S10);
        await RunAsync();
        _pauses.SetPaused(PipelineId, Paused, true);
        _lake.Add(S11);
        _lake.Add(S12);
        _lake.Add(S13);
        await RunAsync();
        Assert.Equal([S10], await ConsolidatedSnapshotsAsync(Paused));
        Assert.Equal([S10, S11, S12, S13], await ConsolidatedSnapshotsAsync(Other));
    }

    private async Task<string> RunAsync()
    {
        var jobId = $"job-{++_jobCount}";
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            _jobs,
            TestPipelines.Create(_options, new PipelineStore(_options), connections),
            new PipelineStateStore(_options),
            _pauses,
            new FakeAdlsFactory(_lake, _portal),
            _manifests,
            _options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask { Id = $"task-{jobId}", JobId = jobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        return jobId;
    }

    // Cada fila lleva en Name el snapshot del que viene (un Id por snapshot y tabla).
    private async Task<List<string>> ConsolidatedSnapshotsAsync(string entity)
    {
        await using var stream = await _portal.OpenParquetReadAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, entity));
        return await SnapshotsInAsync(stream);
    }

    private async Task<List<string>> DeltaSnapshotsAsync(string jobId, string entity)
    {
        await using var stream = File.OpenRead(_manifests.GetDeltaPath(PipelineId, jobId, entity));
        return await SnapshotsInAsync(stream);
    }

    private static async Task<List<string>> SnapshotsInAsync(Stream stream)
    {
        var names = new List<string>();
        await foreach (var row in ParquetMaterializer.ReadStreamingAsync(stream, LakeClient.Schema(""), CancellationToken.None))
        {
            names.Add((string)row["Name"]!);
        }

        names.Sort(StringComparer.Ordinal);
        return names;
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // El lago: carpetas de snapshot que se añaden o borran entre jobs, cada una con una fila por
    // tabla. La carpeta "en escritura" (el límite seguro) va siempre una hora después de la última.
    private sealed class LakeClient : IAdlsClient
    {
        private readonly List<string> _snapshots = [];
        private readonly HashSet<string> _removed = [];

        public static CdmEntitySchema Schema(string entity) => new()
        {
            EntityName = entity,
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(100)" },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            ],
        };

        public void Add(string snapshot) => _snapshots.Add(snapshot);

        public void Remove(string snapshot) => _removed.Add(snapshot);

        private string Settled => SnapshotFolderTime.TryParse(_snapshots[^1], out var last)
            ? last.AddHours(1).UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : throw new InvalidOperationException();

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Settled);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. _snapshots.Where(s => !_removed.Contains(s)), Settled]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            _removed.Contains(snapshot)
                ? throw new InvalidOperationException($"{snapshot} no existe")
                : Task.FromResult<IReadOnlyList<string>>([Paused, Other]);

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(Schema(entity));

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            var id = new Guid(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(snapshot + entity)));
            SnapshotFolderTime.TryParse(snapshot, out var at);
            yield return $"{id},{snapshot},{at.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}";
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
