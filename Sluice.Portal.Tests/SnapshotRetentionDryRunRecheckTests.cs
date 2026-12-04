using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// R5: en simulación (el valor por defecto) el barrido no borra nada, así que el conjunto elegible
// crece en cada pasada; la recomprobación por carpeta (jobs en curso, estados, análisis completo)
// lo hacía cuadrático. El recuento sale del análisis inicial del almacén, con el mismo resultado
// observable. En borrado real la recomprobación por carpeta se mantiene (red de seguridad): la fija
// SnapshotRetentionServiceSweepTests.SweepAsync_InterruptsDelete_WhenJobStartsRunningMidLoop.
public sealed class SnapshotRetentionDryRunRecheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int K = SnapshotRetentionService.KeepLastProcessedSnapshots;
    private const string Settled = "2026-06-24T08.00.00Z";

    // Procesados 24, piso 14: los 10 más viejos (1 a 10 de mayo) superan los 7 días.
    private static readonly List<string> Snapshots = Enumerable.Range(1, K + 10)
        .Select(i => $"2026-05-{i:D2}T08.00.00Z")
        .Append(Settled)
        .ToList();

    private static readonly string Newest = Snapshots[^2];

    // --- coste: llamadas constantes, no una por carpeta ---

    [Fact]
    public async Task Simulacion_ConMilesDeElegibles_ListaJobsYLeeEstadosUnNumeroConstanteDeVeces()
    {
        var small = await MeasureDryRun(eligible: 20);
        var large = await MeasureDryRun(eligible: 2_000);

        Assert.Equal(20, small.WouldDelete);
        Assert.Equal(2_000, large.WouldDelete);
        Assert.Equal(small.ListRunningCalls, large.ListRunningCalls);
        Assert.Equal(small.GetStateCalls, large.GetStateCalls);
        Assert.True(large.ListRunningCalls <= 2, $"ListRunning: {large.ListRunningCalls} llamadas");
        Assert.True(large.GetStateCalls <= 10, $"GetState: {large.GetStateCalls} lecturas");
    }

    private static async Task<(int WouldDelete, int ListRunningCalls, int GetStateCalls)> MeasureDryRun(int eligible)
    {
        var folders = Folders(eligible);
        var jobs = new CountingJobs();
        var pipelines = new CountingPipelines(
            Row("pipe-a", "src-1", folders[^2]),
            Row("pipe-b", "src-1", folders[^2]));
        var result = await new SnapshotRetentionService(
                pipelines, jobs, new LakeFactory(new Lake(folders)), new RecordingActivityLog(),
                NullLogger<SnapshotRetentionService>.Instance)
            .SweepAsync(Now, Settings(dryRun: true));

        return (result.WouldDelete, jobs.ListRunningCalls, pipelines.GetStateCalls);
    }

    // eligible carpetas de más de 7 días por encima del piso, cada 5 minutos, más la asentada.
    private static List<string> Folders(int eligible)
    {
        var start = Now - TimeSpan.FromDays(200);
        return Enumerable.Range(0, eligible + K)
            .Select(i => start.AddMinutes(5 * i).ToString("yyyy-MM-dd'T'HH.mm.ss'Z'"))
            .Append(Settled)
            .ToList();
    }

    // --- equivalencia: mismo resultado y mismas entradas que la recomprobación por carpeta ---

    [Fact]
    public async Task Simulacion_UnPipeline_CuentaLasElegiblesYAnotaPipelineYTotal()
    {
        var activity = new RecordingActivityLog();
        var lake = new Lake(Snapshots);

        var result = await DryRun(lake, activity, running: null, consolidated: null, Row("pipe-a", "src-1", Newest));

        Assert.Equal(10, result.WouldDelete);
        Assert.True(result.DryRun);
        Assert.Equal(0, result.Deleted);
        Assert.Empty(lake.DeletedFolders);
        Assert.Equal(
        [
            ("snapshot-retention.dry-run", "Pipeline pipe-a: 10 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Simulación global: 10 snapshot(s) elegibles para purga (antigüedad 7d).", "info"),
        ], activity.Entries);
    }

    // Dos almacenes: el total global suma los de cada uno.
    [Fact]
    public async Task Simulacion_DosAlmacenes_ElTotalSumaAmbos()
    {
        var activity = new RecordingActivityLog();
        var lakes = new LakeFactory(new Lake(Snapshots)) { PerSource = { ["src-2"] = new Lake(Snapshots) } };

        var result = await DryRun(lakes, activity, running: null, consolidated: null,
            Row("pipe-a", "src-1", Newest),
            Row("pipe-b", "src-2", Snapshots[14]));

        // B: 15 procesados, piso 14, solo sobra la del 1 de mayo.
        Assert.Equal(11, result.WouldDelete);
        Assert.Equal(
        [
            ("snapshot-retention.dry-run", "Pipeline pipe-a: 10 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Pipeline pipe-b: 1 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Simulación global: 11 snapshot(s) elegibles para purga (antigüedad 7d).", "info"),
        ], activity.Entries);
    }

    // Dos pipelines leen el mismo almacén: una sola pasada, con el suelo del más atrasado.
    [Fact]
    public async Task Simulacion_DosPipelinesMismoAlmacen_UnaPasadaConElSueloDelMasAtrasado()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: null, consolidated: null,
            Row("pipe-a", "src-1", Newest),
            Row("pipe-b", "src-1", Snapshots[19]));

        Assert.Equal(6, result.WouldDelete);
        Assert.Equal(
        [
            ("snapshot-retention.dry-run", "Pipeline pipe-a: 6 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Simulación global: 6 snapshot(s) elegibles para purga (antigüedad 7d).", "info"),
        ], activity.Entries);
    }

    // Dos conexiones distintas al mismo container: una sola pasada y el suelo de la más atrasada.
    [Fact]
    public async Task Simulacion_DosConexionesMismoContainer_UnaPasadaConElSueloDeLaMasAtrasada()
    {
        var activity = new RecordingActivityLog();
        var lake = new Lake(Snapshots);
        var factory = new LakeFactory(lake)
        {
            PerSource = { ["conn-2"] = lake },
            StoreKeys = { ["conn-1"] = "lake/dataverse", ["conn-2"] = "lake/dataverse" },
        };

        var result = await DryRun(factory, activity, running: null, consolidated: null,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", Snapshots[19]));

        Assert.Equal(6, result.WouldDelete);
        Assert.Equal(
        [
            ("snapshot-retention.dry-run", "Pipeline pipe-a: 6 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Simulación global: 6 snapshot(s) elegibles para purga (antigüedad 7d).", "info"),
        ], activity.Entries);
    }

    [Fact]
    public async Task Simulacion_BackfillPendiente_ProtegeDesdeElPrimerSnapshotARreleer()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: null, consolidated: null,
            Row("pipe-a", "src-1", Newest, backfillFrom: "2026-05-05T08.00.00Z"));

        Assert.Equal(4, result.WouldDelete);
        Assert.Equal(
        [
            ("snapshot-retention.dry-run", "Pipeline pipe-a: 4 snapshot(s) elegibles (simulación, sin borrar).", "info"),
            ("snapshot-retention.dry-run", "Simulación global: 4 snapshot(s) elegibles para purga (antigüedad 7d).", "info"),
        ], activity.Entries);
    }

    [Fact]
    public async Task Simulacion_CertificacionIncompleta_SeOmiteSinContar()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: null,
            consolidated: new HashSet<string> { "pipe-a/custtable.parquet" },
            Row("pipe-a", "src-1", Newest),
            Row("pipe-b", "src-1", Newest));

        Assert.Equal(0, result.WouldDelete);
        Assert.Equal(1, result.PipelinesSkippedCertification);
        Assert.Equal(
        [
            ("snapshot-retention.skip", "Pipeline pipe-b: purga omitida — faltan parquet consolidados: custtable.", "warning"),
        ], activity.Entries);
    }

    [Fact]
    public async Task Simulacion_CertificacionCompleta_CuentaLasElegibles()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: null,
            consolidated: new HashSet<string> { "pipe-a/custtable.parquet" },
            Row("pipe-a", "src-1", Newest));

        Assert.Equal(10, result.WouldDelete);
        Assert.Equal(0, result.PipelinesSkippedCertification);
    }

    [Fact]
    public async Task Simulacion_JobEnCursoAntesDelBarrido_SeOmiteElAlmacenSinContar()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: "pipe-b", consolidated: null,
            Row("pipe-a", "src-1", Newest),
            Row("pipe-b", "src-1", Newest));

        Assert.Equal(0, result.WouldDelete);
        Assert.Equal(1, result.PipelinesSkippedRunning);
        Assert.Empty(activity.Entries);
    }

    [Fact]
    public async Task Simulacion_PipelineSinEstado_NoCuentaNada()
    {
        var activity = new RecordingActivityLog();

        var result = await DryRun(new Lake(Snapshots), activity, running: null, consolidated: null,
            Row("pipe-a", "src-1", Newest),
            Row("pipe-b", "src-1", null));

        Assert.Equal(0, result.WouldDelete);
        Assert.Empty(activity.Entries);
    }

    // --- helpers ---

    private static AppSettings Settings(bool dryRun, bool requireParquet = false) => new()
    {
        SourceSnapshotRetentionDays = 7,
        SourceSnapshotRetentionDryRun = dryRun,
        SourceSnapshotRetentionRequireParquet = requireParquet,
    };

    private static Task<SnapshotRetentionSweepResult> DryRun(
        Lake lake,
        RecordingActivityLog activity,
        string? running,
        IReadOnlySet<string>? consolidated,
        params (string Id, string SourceId, PipelineState State)[] rows) =>
        DryRun(new LakeFactory(lake), activity, running, consolidated, rows);

    private static Task<SnapshotRetentionSweepResult> DryRun(
        LakeFactory factory,
        RecordingActivityLog activity,
        string? running,
        IReadOnlySet<string>? consolidated,
        params (string Id, string SourceId, PipelineState State)[] rows)
    {
        factory.Consolidated = consolidated;
        return new SnapshotRetentionService(
                new CountingPipelines(rows),
                new CountingJobs { RunningPipelineId = running },
                factory,
                activity,
                NullLogger<SnapshotRetentionService>.Instance)
            .SweepAsync(Now, Settings(dryRun: true, requireParquet: consolidated is not null));
    }

    private static (string Id, string SourceId, PipelineState State) Row(
        string id, string sourceId, string? lastProcessed, string? backfillFrom = null) =>
        (id, sourceId, new PipelineState
        {
            PipelineId = id,
            LastProcessedSnapshot = lastProcessed,
            Tables = new() { ["custtable"] = new TableState() },
            PendingBackfill = backfillFrom is null ? new() : new() { ["custtable"] = backfillFrom },
        });

    // Cuenta los listados de jobs en curso (en producción, un listado del índice de jobs).
    private sealed class CountingJobs : IJobService
    {
        public string? RunningPipelineId { get; init; }
        public int ListRunningCalls { get; private set; }

        public IReadOnlyList<Job> ListRunning()
        {
            ListRunningCalls++;
            return RunningPipelineId is null
                ? []
                : [new Job { Id = "job-run", PipelineId = RunningPipelineId, Type = JobType.Incremental, Status = JobStatus.Running }];
        }

        public Job Create(Job job) => throw new NotSupportedException();
        public Job? Get(string id) => throw new NotSupportedException();
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            throw new NotSupportedException();
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => throw new NotSupportedException();
        public Job? Update(string id, Job job) => throw new NotSupportedException();
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new NotSupportedException();
    }

    // Cuenta las lecturas de estado (en producción, un fichero en disco por lectura).
    private sealed class CountingPipelines(params (string Id, string SourceId, PipelineState State)[] rows) : IPipelineService
    {
        private readonly List<Pipeline> _pipelines = rows
            .Select(r => new Pipeline { Id = r.Id, Name = r.Id, SourceId = r.SourceId, DestinationId = "dst-1", Enabled = true })
            .ToList();

        public int GetStateCalls { get; private set; }

        public IReadOnlyList<Pipeline> List() => _pipelines;
        public Pipeline? Get(string id) => _pipelines.FirstOrDefault(p => p.Id == id);

        public PipelineState GetState(string pipelineId)
        {
            GetStateCalls++;
            return rows.First(r => r.Id == pipelineId).State;
        }

        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    // Un lago por conexión (src-1 por defecto; cada conexión es su propio almacén).
    private sealed class LakeFactory(Lake lake) : IAdlsClientFactory
    {
        public Dictionary<string, Lake> PerSource { get; } = new(StringComparer.Ordinal);
        public IReadOnlySet<string>? Consolidated { get; set; }

        // Conexiones distintas al mismo almacén físico (misma clave); sin entrada, cada una el suyo.
        public Dictionary<string, string> StoreKeys { get; } = new(StringComparer.Ordinal);

        public string? SnapshotStoreKey(string connectionId) => StoreKeys.GetValueOrDefault(connectionId) ?? connectionId;

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(PerSource.GetValueOrDefault(connectionId) ?? lake);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IParquetStore>(new ConsolidatedStore(Consolidated ?? new HashSet<string>()));

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class Lake(IReadOnlyList<string> snapshots) : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(Settled);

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
}
