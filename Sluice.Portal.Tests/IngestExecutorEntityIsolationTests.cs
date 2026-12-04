using Sluice.Portal.Tests.Fakes;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Regresión: antes del fix, una excepción al leer/parsear UNA entidad (schema corrupto, CSV
// inválido, etc.) se propagaba fuera del bucle de entidades y abortaba TODO el ingest — las
// demás entidades sanas de las ~95 tablas de un pipeline real no llegaban a consolidarse.
// IngestExecutor ahora aísla el fallo por entidad, igual que ya hacía SqlExecutor.
public sealed class IngestExecutorEntityIsolationTests : IDisposable
{
    private readonly string _dataDir;

    public IngestExecutorEntityIsolationTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_OneEntityFails_OthersStillConsolidateAndJobEndsPartial()
    {
        const string pipelineId = "pipe-1";
        const string jobId = "job-ingest-1";
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z"; // changelog "en escritura": marca el límite seguro

        var options = Options.Create(new AppOptions { DataDir = _dataDir });

        var pipelines = new PipelineStore(options);
        pipelines.Save(new Pipeline
        {
            Id = pipelineId,
            Name = "Sales",
            SourceId = "src-1",
            DestinationId = "dst-1",
            Enabled = true,
        });
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var pipelineService = TestPipelines.Create(options, pipelines, connections);

        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running" },
        });

        var schema = new CdmEntitySchema
        {
            EntityName = "good",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(MAX)" },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            ],
        };

        const string goodCsv = """
            11111111-1111-1111-1111-111111111111,Alice,2026-06-08T10:00:00Z
            22222222-2222-2222-2222-222222222222,Bob,2026-06-08T10:05:00Z
            """;

        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good", "bad"] },
            schemaByEntity: new() { ["good"] = schema },
            csvByEntity: new() { ["good"] = goodCsv });

        var executor = new IngestExecutor(
            jobs,
            pipelineService,
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new SingleAdlsClientFactory(adlsClient),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask
        {
            Id = "task-ingest",
            JobId = jobId,
            PipelineId = pipelineId,
            Stage = PipelineStage.Ingest,
        });

        var manifest = new IngestManifestStore(options).Load(pipelineId, jobId);
        Assert.NotNull(manifest);
        var manifestEntity = Assert.Single(manifest!.Entities);
        Assert.Equal("good", manifestEntity.Entity, ignoreCase: true);

        var job = jobs.Get(jobId);
        Assert.NotNull(job);
        Assert.Equal(JobStatus.Partial, job!.Status);
        Assert.Equal("error", job.StageStatus["ingest"]);

        var goodResult = job.Entities.Single(e => string.Equals(e.Entity, "good", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("ok", goodResult.Status);

        var badResult = job.Entities.Single(e => string.Equals(e.Entity, "bad", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("error", badResult.Status);
        Assert.Contains("simulated schema failure", badResult.Message);

        // Con una entidad fallida el snapshot NO se da por procesado: si avanzara, el siguiente
        // Incremental/Retry no lo reintentaría y los datos de "bad" se perderían en silencio.
        // Las entidades sanas sí registran su estado (re-ingerirlas es idempotente).
        var state = new PipelineStateStore(options).GetOrCreate(pipelineId);
        Assert.Null(state.LastProcessedSnapshot);
        Assert.True(state.Tables.ContainsKey("good"));
    }

    // Una cancelación (SIGTERM/redeploy) a mitad de ingest no es un fallo de entidad: debe
    // propagarse sin marcar entidades como fallidas ni dar el snapshot por procesado.
    [Fact]
    public async Task ExecuteAsync_Cancelled_PropagatesAndDoesNotAdvanceState()
    {
        const string pipelineId = "pipe-3";
        const string jobId = "job-ingest-3";
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";

        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var pipelines = new PipelineStore(options);
        pipelines.Save(new Pipeline { Id = pipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running" },
        });

        var schema = new CdmEntitySchema
        {
            EntityName = "good",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            ],
        };
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = schema },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });

        var executor = new IngestExecutor(
            jobs,
            TestPipelines.Create(options, pipelines, connections),
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new SingleAdlsClientFactory(adlsClient),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteAsync(new PipelineTask
        {
            Id = "task-ingest-3",
            JobId = jobId,
            PipelineId = pipelineId,
            Stage = PipelineStage.Ingest,
        }, cts.Token));

        Assert.Null(new PipelineStateStore(options).GetOrCreate(pipelineId).LastProcessedSnapshot);
        Assert.Empty(jobs.Get(jobId)!.Entities);
    }

    // Regresión del enmascaramiento de fallos parciales: una entidad falla (OOM simulado) en el
    // primer snapshot procesado (el que "trae" el volcado grande) pero tiene éxito en el segundo
    // (incremental, pequeño) — antes del fix, esto quedaba invisible: la entidad terminaba "ok"
    // sin ninguna señal de que se perdió el snapshot fallido. Pasa con una tabla de log muy grande
    // en un snapshot (OutOfMemoryException al leer el CSV).
    [Fact]
    public async Task ExecuteAsync_EntityFailsInEarlySnapshot_SucceedsLater_JobIsPartialWithWarning()
    {
        const string pipelineId = "pipe-2";
        const string jobId = "job-ingest-2";
        const string bigSnapshot = "2026-06-08T09.00.00Z";
        const string smallSnapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";

        var options = Options.Create(new AppOptions { DataDir = _dataDir });

        var pipelines = new PipelineStore(options);
        pipelines.Save(new Pipeline
        {
            Id = pipelineId,
            Name = "Sales",
            SourceId = "src-1",
            DestinationId = "dst-1",
            Enabled = true,
        });
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var pipelineService = TestPipelines.Create(options, pipelines, connections);

        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running" },
        });

        var schema = new CdmEntitySchema
        {
            EntityName = "growing",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(MAX)" },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            ],
        };

        const string smallCsv = """
            33333333-3333-3333-3333-333333333333,Carol,2026-06-08T10:05:00Z
            """;

        var adlsClient = new FakeAdlsClient(
            snapshots: [bigSnapshot, smallSnapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [bigSnapshot] = ["growing"], [smallSnapshot] = ["growing"] },
            schemaByEntity: new() { ["growing"] = schema },
            csvByEntity: new() { ["growing"] = smallCsv },
            failCsvFor: [(bigSnapshot, "growing")]);

        var executor = new IngestExecutor(
            jobs,
            pipelineService,
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new SingleAdlsClientFactory(adlsClient),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask
        {
            Id = "task-ingest-2",
            JobId = jobId,
            PipelineId = pipelineId,
            Stage = PipelineStage.Ingest,
        });

        var manifest = new IngestManifestStore(options).Load(pipelineId, jobId);
        Assert.NotNull(manifest);
        var manifestEntity = Assert.Single(manifest!.Entities);
        Assert.Equal("growing", manifestEntity.Entity, ignoreCase: true);

        var job = jobs.Get(jobId);
        Assert.NotNull(job);
        // Antes del fix: JobStatus.Done / StageStatus "done" (fallo enmascarado). Con el fix:
        // Partial, porque hubo un fallo parcial aunque la entidad terminó con datos.
        Assert.Equal(JobStatus.Partial, job!.Status);

        var result = job.Entities.Single(e => string.Equals(e.Entity, "growing", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("ok", result.Status);
        Assert.Contains("ADVERTENCIA", result.Message);
        Assert.Contains(bigSnapshot, result.Message);
        Assert.Contains("OutOfMemoryException", result.Message);

        // Los datos del snapshot fallido no se cargaron: no se da por procesado, así el
        // siguiente run vuelve a leer bigSnapshot.
        Assert.Null(new PipelineStateStore(options).GetOrCreate(pipelineId).LastProcessedSnapshot);
    }

    // Salida temprana "sin snapshots nuevos": IngestExecutor guarda con la copia del job leída al
    // empezar (obsoleta tras su propio Update de inicio). El inicio de la etapa solo sobrevive si
    // ese último Update lo vuelve a escribir junto al fin.
    [Fact]
    public async Task ExecuteAsync_NoNewSnapshots_RecordsStageStartAndFinish()
    {
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-nonew", "job-nonew");
        var adlsClient = new FakeAdlsClient(
            snapshots: [currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new(),
            schemaByEntity: new(),
            csvByEntity: new());

        var before = DateTimeOffset.UtcNow;
        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-nonew", "job-nonew"));

        var job = jobs.Get("job-nonew")!;
        Assert.Equal("done", job.StageStatus["ingest"]);
        var timing = job.StageTimings["ingest"];
        Assert.NotNull(timing.StartedAt);
        Assert.NotNull(timing.FinishedAt);
        Assert.True(timing.StartedAt >= before);
        Assert.True(timing.StartedAt <= timing.FinishedAt);
        Assert.Equal(0, JobSummary.GetInt(job, "snapshotsSelected"));
        Assert.Equal(0, JobSummary.GetInt(job, "snapshotsProcessed"));
        Assert.Contains(job.Events, e => e.Message == JobEventMarkers.NoNewSnapshots);
    }

    [Fact]
    public async Task ExecuteAsync_Blocked_RecordsStageStartAndFinish()
    {
        var (options, jobs) = SetUpPipelineAndJob("pipe-blocked", "job-blocked");
        // La carpeta del changelog no está en el listado: SnapshotSelector bloquea.
        var adlsClient = new FakeAdlsClient(
            snapshots: ["2026-06-08T10.00.00Z"],
            settledSnapshot: "2026-06-08T11.00.00Z",
            entitiesBySnapshot: new(),
            schemaByEntity: new(),
            csvByEntity: new());

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-blocked", "job-blocked"));

        var job = jobs.Get("job-blocked")!;
        Assert.Equal(JobStatus.Blocked, job.Status);
        var timing = job.StageTimings["ingest"];
        Assert.NotNull(timing.StartedAt);
        Assert.NotNull(timing.FinishedAt);
        Assert.True(timing.StartedAt <= timing.FinishedAt);
    }

    [Fact]
    public async Task ExecuteAsync_Completes_RecordsStageStartAndFinish()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-ok", "job-ok");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-ok", "job-ok"));

        var job = jobs.Get("job-ok")!;
        Assert.Equal("done", job.StageStatus["ingest"]);
        var timing = job.StageTimings["ingest"];
        Assert.NotNull(timing.StartedAt);
        Assert.NotNull(timing.FinishedAt);
        Assert.True(timing.StartedAt <= timing.FinishedAt);
    }

    // Una entidad enorme con un solo CSV: las filas leídas avanzan durante la entidad (por lote,
    // con el throttle de 1 s), no solo al terminarla.
    [Fact]
    public async Task ExecuteAsync_WithProgressStore_ReadRowsAdvanceWithinALargeEntity()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-rows-live", "job-rows-live");
        var clock = new FixedTimeProvider();
        var progressStore = new JobProgressStore(new IngestManifestStore(options), clock);
        var csv = string.Join('\n', Enumerable.Range(0, 12_000).Select(_ => $"{Guid.NewGuid()},2026-06-08T10:00:00Z"));
        long? rowsSeenMidEntity = null;
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["big"] },
            schemaByEntity: new() { ["big"] = SimpleSchema("big") },
            csvByEntity: new() { ["big"] = csv },
            onLine: i =>
            {
                if (i == 4_999)
                {
                    // Pasa el segundo del throttle justo antes de completar el primer lote.
                    clock.Advance(TimeSpan.FromSeconds(2));
                }
                else if (i == 6_000)
                {
                    rowsSeenMidEntity = progressStore.Load("pipe-rows-live", "job-rows-live")!.Steps[JobStepCatalog.Snapshots].Rows;
                }
            });

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-rows-live", "job-rows-live"));

        Assert.Equal(5_000, rowsSeenMidEntity);
        Assert.Equal(12_000, progressStore.Load("pipe-rows-live", "job-rows-live")!.Steps[JobStepCatalog.Snapshots].Rows);
    }

    [Fact]
    public async Task ExecuteAsync_WithProgressStore_RecordsEveryStepWithCounters()
    {
        const string s1 = "2026-06-08T09.00.00Z";
        const string s2 = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-progress", "job-progress");
        var adlsClient = new FakeAdlsClient(
            snapshots: [s1, s2, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [s1] = ["good"], [s2] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var progressStore = new JobProgressStore(new IngestManifestStore(options));

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-progress", "job-progress"));

        var progress = progressStore.Load("pipe-progress", "job-progress");
        Assert.NotNull(progress);
        Assert.Equal("ingest", progress!.Stage);
        Assert.Null(progress.CurrentStep);
        Assert.Equal("done", progress.Steps[JobStepCatalog.Discover].Status);
        var snapshots = progress.Steps[JobStepCatalog.Snapshots];
        Assert.Equal("done", snapshots.Status);
        Assert.Equal(2, snapshots.Done);
        Assert.Equal(2, snapshots.Total);
        Assert.Equal(2, snapshots.Rows);
        var consolidate = progress.Steps[JobStepCatalog.Consolidate];
        Assert.Equal("done", consolidate.Status);
        Assert.Equal(1, consolidate.Done);
        Assert.Equal(1, consolidate.Total);
        Assert.Equal("done", progress.Steps[JobStepCatalog.Register].Status);
        Assert.All(progress.Steps.Values, step => Assert.NotNull(step.FinishedAt));
    }

    [Fact]
    public async Task ExecuteAsync_WithProgressStore_EntityFailure_MarksSnapshotsStepError()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-progress-err", "job-progress-err");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good", "bad"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var progressStore = new JobProgressStore(new IngestManifestStore(options));

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-progress-err", "job-progress-err"));

        var progress = progressStore.Load("pipe-progress-err", "job-progress-err")!;
        var snapshots = progress.Steps[JobStepCatalog.Snapshots];
        Assert.Equal("error", snapshots.Status);
        Assert.Equal(1, snapshots.Done);
        Assert.Equal(1, snapshots.Failed);
    }

    [Fact]
    public async Task ExecuteAsync_WithProgressStore_NoNewSnapshots_SkipsRemainingSteps()
    {
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-progress-nonew", "job-progress-nonew");
        var adlsClient = new FakeAdlsClient(
            snapshots: [currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new(),
            schemaByEntity: new(),
            csvByEntity: new());
        var progressStore = new JobProgressStore(new IngestManifestStore(options));

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-progress-nonew", "job-progress-nonew"));

        var steps = progressStore.Load("pipe-progress-nonew", "job-progress-nonew")!.Steps;
        Assert.Equal("done", steps[JobStepCatalog.Discover].Status);
        Assert.Equal("skipped", steps[JobStepCatalog.Snapshots].Status);
        Assert.Equal("skipped", steps[JobStepCatalog.Consolidate].Status);
        Assert.Equal("skipped", steps[JobStepCatalog.Register].Status);
    }

    [Fact]
    public async Task ExecuteAsync_WithProgressStore_Blocked_MarksDiscoverBlocked()
    {
        var (options, jobs) = SetUpPipelineAndJob("pipe-progress-blocked", "job-progress-blocked");
        var adlsClient = new FakeAdlsClient(
            snapshots: ["2026-06-08T10.00.00Z"],
            settledSnapshot: "2026-06-08T11.00.00Z",
            entitiesBySnapshot: new(),
            schemaByEntity: new(),
            csvByEntity: new());
        var progressStore = new JobProgressStore(new IngestManifestStore(options));

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-progress-blocked", "job-progress-blocked"));

        var steps = progressStore.Load("pipe-progress-blocked", "job-progress-blocked")!.Steps;
        Assert.Equal("blocked", steps[JobStepCatalog.Discover].Status);
        Assert.Equal("pending", steps[JobStepCatalog.Snapshots].Status);
    }

    // Incremental con consolidado previo: además del consolidado (todo), un delta en DATA_DIR con
    // solo las filas de los snapshots de esta corrida, para que SQL no remergee la tabla entera.
    [Fact]
    public async Task ExecuteAsync_Incremental_with_previous_consolidated_writes_a_delta_with_only_this_runs_rows()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        const string oldId = "11111111-1111-1111-1111-111111111111";
        const string freshId = "33333333-3333-3333-3333-333333333333";
        var (options, jobs) = SetUpPipelineAndJob("pipe-delta", "job-delta");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = $"{freshId},2026-06-08T10:00:00Z" });
        await using (var previous = new MemoryStream())
        {
            await ParquetMaterializer.WriteToStreamAsync(previous, SimpleSchema("good"),
                [new Dictionary<string, object?> { ["Id"] = Guid.Parse(oldId), ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-01T00:00:00Z") }]);
            previous.Position = 0;
            await ((IParquetStore)adlsClient).UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-delta", "good"), previous);
        }

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-delta", "job-delta"));

        var manifests = new IngestManifestStore(options);
        var entry = Assert.Single(manifests.Load("pipe-delta", "job-delta")!.Entities);
        Assert.True(entry.HasDelta);
        await using var delta = File.OpenRead(manifests.GetDeltaPath("pipe-delta", "job-delta", "good"));
        var deltaRows = await ParquetMaterializer.ReadFromStreamAsync(delta, SimpleSchema("good"));
        Assert.Equal(Guid.Parse(freshId), Assert.Single(deltaRows)["Id"]);
        Assert.Equal(2, entry.FilteredRows); // el consolidado sigue teniendo todo
    }

    // El esquema de la tabla cambió respecto al consolidado anterior: una columna que ya no llega y
    // un cambio de tipo quedan avisados en el job, con su código.
    [Fact]
    public async Task ExecuteAsync_reports_schema_changes_against_the_previous_consolidated_schema()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-schema", "job-schema");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var previous = new CdmEntitySchema
        {
            EntityName = "good",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "NVARCHAR(MAX)" },
                new CdmAttribute { Name = "legacy", SqlType = "BIGINT" },
            ],
        };
        await ((IParquetStore)adlsClient).UploadTextAsync(
            IngestManifestStore.GetConsolidatedSchemaBlobPath("pipe-schema", "good"),
            System.Text.Json.JsonSerializer.Serialize(previous, JsonDefaults.Options));

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-schema", "job-schema"));

        var events = jobs.Get("job-schema")!.Events;
        var removed = Assert.Single(events, e => e.Code == SchemaDiff.ColumnsRemovedCode);
        Assert.Equal(EventLevel.Warning, removed.Level);
        Assert.Contains("legacy", removed.Message);
        var retyped = Assert.Single(events, e => e.Code == SchemaDiff.TypeChangedCode);
        Assert.Contains("SinkModifiedOn NVARCHAR(MAX) → DATETIME2(7)", retyped.Message);
        Assert.DoesNotContain(events, e => e.Code == SchemaDiff.ColumnsAddedCode);
    }

    // Parquet en el disco del portal: el ingest guarda el consolidado y su esquema en el almacén que
    // devuelve la factoría según parquet_storage, no en el cliente ADLS del origen.
    [Fact]
    public async Task ExecuteAsync_writes_the_consolidated_parquet_to_the_factory_store()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-portal", "job-portal");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));

        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal).ExecuteAsync(IngestTask("pipe-portal", "job-portal"));

        Assert.True(await portal.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-portal", "good")));
        Assert.NotNull(await portal.ReadTextAsync(IngestManifestStore.GetConsolidatedSchemaBlobPath("pipe-portal", "good")));
        Assert.False(await ((IParquetStore)adlsClient).ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-portal", "good")));
    }

    // Consolidado ausente con versiones guardadas (publicación cortada entre sus renames, o borrado a
    // mano): reconstruirlo solo con los snapshots nuevos perdería la historia, así que esa tabla se
    // para (queda en error con el mensaje para el operador).
    [Fact]
    public async Task ExecuteAsync_refuses_to_rebuild_a_missing_consolidated_that_has_versions()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-gone", "job-gone");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));
        var version = ParquetVersions.ParquetPath("pipe-gone", "good", "20261001T000000000Z");
        await portal.UploadParquetAsync(version, new MemoryStream([1, 2, 3]));
        new PipelineStateStore(options).Save(new PipelineState
        {
            PipelineId = "pipe-gone",
            Tables = new() { ["good"] = new TableState { RowCount = 1, LastSnapshot = "2026-06-07T10.00.00Z" } },
        });

        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal).ExecuteAsync(IngestTask("pipe-gone", "job-gone"));

        var job = jobs.Get("job-gone")!;
        Assert.Equal(JobStatus.Error, job.Status);
        var good = Assert.Single(job.Entities);
        Assert.Equal("error", good.Status);
        Assert.Contains("hay versiones anteriores", good.Message);
        Assert.False(await portal.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-gone", "good")));
    }

    // Un ingest que se aborta tras transcodificar (aquí, listar las tablas del segundo snapshot lanza)
    // no deja su staging en el volumen: antes solo se borraba al final del camino feliz y se acumulaba.
    [Fact]
    public async Task ExecuteAsync_that_fails_deletes_its_staging()
    {
        const string first = "2026-06-08T10.00.00Z";
        const string second = "2026-06-08T10.30.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-staging-fail", "job-staging-fail");
        var adlsClient = new FakeAdlsClient(
            snapshots: [first, second, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [first] = ["good"], [second] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" },
            failListEntitiesFor: [second]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-staging-fail", "job-staging-fail")));

        Assert.False(Directory.Exists(new IngestManifestStore(options).GetStagingRoot("job-staging-fail")));
    }

    // D3: una tabla cuya consolidación lanza (aquí, su consolidado anterior está corrupto) no para al
    // resto, igual que una que falla al leerse: queda en error con su evento y fuera del manifest, su
    // consolidado publicado sigue intacto, la sana se consolida y avanza su estado, y el snapshot no
    // se da por procesado. Va primera para que la sana se consolide después del fallo.
    [Fact]
    public async Task ExecuteAsync_a_table_whose_consolidation_fails_does_not_stop_the_others()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-consfail", "job-consfail");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["bad", "good"] },
            schemaByEntity: new() { ["bad"] = SimpleSchema("bad"), ["good"] = SimpleSchema("good") },
            csvByEntity: new()
            {
                ["bad"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z",
                ["good"] = "22222222-2222-2222-2222-222222222222,2026-06-08T10:00:00Z",
            });
        var badConsolidated = IngestManifestStore.GetConsolidatedBlobPath("pipe-consfail", "bad");
        await ((IParquetStore)adlsClient).UploadParquetAsync(badConsolidated, new MemoryStream([1, 2, 3]));
        var progressStore = new JobProgressStore(new IngestManifestStore(options));

        await CreateExecutor(options, jobs, adlsClient, progressStore).ExecuteAsync(IngestTask("pipe-consfail", "job-consfail"));

        var job = jobs.Get("job-consfail")!;
        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Equal("error", job.StageStatus["ingest"]);
        Assert.Equal("ok", job.Entities.Single(e => e.Entity == "good").Status);
        var bad = job.Entities.Single(e => e.Entity == "bad");
        Assert.Equal("error", bad.Status);
        Assert.Contains("consolidación", bad.Message);
        var failed = Assert.Single(job.Events, e => e.MessageKey == "Event.Ingest.ConsolidationFailed");
        Assert.Equal(EventLevel.Error, failed.Level);
        Assert.StartsWith("bad:", failed.Message);

        var manifest = new IngestManifestStore(options).Load("pipe-consfail", "job-consfail")!;
        Assert.Equal("good", Assert.Single(manifest.Entities).Entity);

        var state = new PipelineStateStore(options).GetOrCreate("pipe-consfail");
        Assert.Null(state.LastProcessedSnapshot);
        Assert.True(state.Tables.ContainsKey("good"));
        Assert.False(state.Tables.ContainsKey("bad"));

        Assert.True(await ((IParquetStore)adlsClient).ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-consfail", "good")));
        await using (var previous = await ((IParquetStore)adlsClient).OpenParquetReadAsync(badConsolidated))
        {
            Assert.Equal(3, previous.Length);
        }

        Assert.False(await ((IParquetStore)adlsClient).ParquetExistsAsync(badConsolidated + ".uploading"));
        Assert.False(Directory.Exists(new IngestManifestStore(options).GetStagingRoot("job-consfail")));

        // El fallo es del paso de consolidación, no del de lectura.
        var steps = progressStore.Load("pipe-consfail", "job-consfail")!.Steps;
        Assert.Equal("done", steps[JobStepCatalog.Snapshots].Status);
        Assert.Equal("error", steps[JobStepCatalog.Consolidate].Status);
        Assert.Equal(1, steps[JobStepCatalog.Consolidate].Failed);
    }

    // La cancelación del worker durante la consolidación no es un fallo de la tabla: se propaga (aunque
    // llegue traducida a otra excepción), sin marcar tablas ni avanzar el estado.
    [Fact]
    public async Task ExecuteAsync_cancelled_during_consolidation_propagates()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-conscancel", "job-conscancel");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["first", "second"] },
            schemaByEntity: new() { ["first"] = SimpleSchema("first"), ["second"] = SimpleSchema("second") },
            csvByEntity: new()
            {
                ["first"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z",
                ["second"] = "22222222-2222-2222-2222-222222222222,2026-06-08T10:00:00Z",
            });
        using var cts = new CancellationTokenSource();
        var store = new HookedParquetStore(new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet")))
        {
            OnExists = path =>
            {
                if (path == IngestManifestStore.GetConsolidatedBlobPath("pipe-conscancel", "first"))
                {
                    cts.Cancel();
                    throw new IOException("simulated transport error after cancellation");
                }
            },
        };

        await Assert.ThrowsAsync<IOException>(() =>
            CreateExecutor(options, jobs, adlsClient, parquetStore: store).ExecuteAsync(IngestTask("pipe-conscancel", "job-conscancel"), cts.Token));

        var job = jobs.Get("job-conscancel")!;
        Assert.Empty(job.Entities);
        Assert.DoesNotContain(job.Events, e => e.Level == EventLevel.Error);
        Assert.Null(new PipelineStateStore(options).GetOrCreate("pipe-conscancel").LastProcessedSnapshot);
        Assert.Null(new IngestManifestStore(options).Load("pipe-conscancel", "job-conscancel"));
    }

    // Un fallo entre los dos renames de la publicación (el anterior ya archivado, el nuevo aún sin
    // ocupar su sitio) deja esa tabla sin consolidado y con su versión. Aislarlo no empeora nada: la
    // tabla queda en error y fuera del manifest, la otra sigue, y el siguiente job lo detecta y para
    // solo esa tabla con el mensaje de restaurar un punto.
    [Fact]
    public async Task ExecuteAsync_a_publish_cut_between_its_renames_fails_only_that_table()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-cut", "job-cut-1");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["bad", "good"] },
            schemaByEntity: new() { ["bad"] = SimpleSchema("bad"), ["good"] = SimpleSchema("good") },
            csvByEntity: new()
            {
                ["bad"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z",
                ["good"] = "22222222-2222-2222-2222-222222222222,2026-06-08T10:00:00Z",
            });
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));
        var badConsolidated = IngestManifestStore.GetConsolidatedBlobPath("pipe-cut", "bad");
        var previous = Path.Combine(_dataDir, "previous-cut.parquet");
        await using (var file = File.Create(previous))
        {
            await ParquetMaterializer.WriteToStreamAsync(file, SimpleSchema("bad"),
                [new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-01T00:00:00Z") }]);
        }

        await ParquetVersions.PublishAsync(portal, "pipe-cut", "bad", previous, 1, "{}", new ParquetVersion(), DateTimeOffset.UtcNow.AddDays(-1));
        new PipelineStateStore(options).Save(new PipelineState
        {
            PipelineId = "pipe-cut",
            Tables = new() { ["bad"] = new TableState { RowCount = 1, LastSnapshot = "2026-06-07T10.00.00Z" } },
        });
        var store = new HookedParquetStore(portal)
        {
            OnMove = (from, to) =>
            {
                if (from == badConsolidated + ".uploading" && to == badConsolidated)
                {
                    throw new IOException("simulated failure between the two renames");
                }
            },
        };

        await CreateExecutor(options, jobs, adlsClient, parquetStore: store).ExecuteAsync(IngestTask("pipe-cut", "job-cut-1"));

        var job = jobs.Get("job-cut-1")!;
        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Equal("error", job.Entities.Single(e => e.Entity == "bad").Status);
        Assert.Equal("ok", job.Entities.Single(e => e.Entity == "good").Status);
        Assert.Equal("good", Assert.Single(new IngestManifestStore(options).Load("pipe-cut", "job-cut-1")!.Entities).Entity);
        Assert.False(await portal.ParquetExistsAsync(badConsolidated));
        Assert.True(await ParquetVersions.HasVersionsAsync(portal, "pipe-cut", "bad"));
        Assert.Null(new PipelineStateStore(options).GetOrCreate("pipe-cut").LastProcessedSnapshot);

        jobs.Create(new Job { Id = "job-cut-2", PipelineId = "pipe-cut", Type = JobType.Incremental, Status = JobStatus.Running, CurrentStage = PipelineStage.Ingest });
        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal).ExecuteAsync(IngestTask("pipe-cut", "job-cut-2"));

        var retry = jobs.Get("job-cut-2")!;
        var stopped = retry.Entities.Single(e => e.Entity == "bad");
        Assert.Equal("error", stopped.Status);
        Assert.Contains("hay versiones anteriores", stopped.Message);
        Assert.Equal("ok", retry.Entities.Single(e => e.Entity == "good").Status);
    }

    // Un fallo después de publicar (aquí, al escribir el delta) deja publicado un consolidado con las
    // filas de esta corrida que SQL no recibe: la tabla queda fuera del manifest y el snapshot sin
    // marcar. El siguiente job lo relee y su delta vuelve a traer esas filas (empatan con el consolidado
    // y no pierden frente a él), así que llegan a SQL.
    [Fact]
    public async Task ExecuteAsync_a_failure_after_publishing_still_brings_the_rows_to_the_next_delta()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        const string freshId = "33333333-3333-3333-3333-333333333333";
        var (options, jobs) = SetUpPipelineAndJob("pipe-afterpub", "job-afterpub-1");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = $"{freshId},2026-06-08T10:00:00Z" });
        await using (var previous = new MemoryStream())
        {
            await ParquetMaterializer.WriteToStreamAsync(previous, SimpleSchema("good"),
                [new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-01T00:00:00Z") }]);
            previous.Position = 0;
            await ((IParquetStore)adlsClient).UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-afterpub", "good"), previous);
        }

        // Una carpeta con el nombre del delta hace fallar su escritura, ya publicado el consolidado.
        var manifests = new IngestManifestStore(options);
        Directory.CreateDirectory(manifests.GetDeltaPath("pipe-afterpub", "job-afterpub-1", "good"));

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-afterpub", "job-afterpub-1"));

        Assert.Equal(JobStatus.Error, jobs.Get("job-afterpub-1")!.Status);
        Assert.Empty(manifests.Load("pipe-afterpub", "job-afterpub-1")!.Entities);
        Assert.Equal(2, await ((IParquetStore)adlsClient).CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-afterpub", "good")));
        Assert.Null(new PipelineStateStore(options).GetOrCreate("pipe-afterpub").LastProcessedSnapshot);

        jobs.Create(new Job { Id = "job-afterpub-2", PipelineId = "pipe-afterpub", Type = JobType.Incremental, Status = JobStatus.Running, CurrentStage = PipelineStage.Ingest });
        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-afterpub", "job-afterpub-2"));

        var entry = Assert.Single(manifests.Load("pipe-afterpub", "job-afterpub-2")!.Entities);
        Assert.True(entry.HasDelta);
        await using var delta = File.OpenRead(manifests.GetDeltaPath("pipe-afterpub", "job-afterpub-2", "good"));
        var deltaRows = await ParquetMaterializer.ReadFromStreamAsync(delta, SimpleSchema("good"));
        Assert.Equal(Guid.Parse(freshId), Assert.Single(deltaRows)["Id"]);
        Assert.Equal(snapshot, new PipelineStateStore(options).GetOrCreate("pipe-afterpub").LastProcessedSnapshot);
    }

    // El usuario cancela el job a mitad de leer una entidad (el latido lo ve Cancelled y corta el
    // stage): el staging tampoco se queda.
    [Fact]
    public async Task ExecuteAsync_cancelled_by_the_user_deletes_its_staging()
    {
        var (options, staging) = await RunCancelledMidEntityAsync("job-staging-cancel", markJobCancelled: true);

        Assert.False(Directory.Exists(new IngestManifestStore(options).GetStagingRoot(staging)));
    }

    // Lease perdido (o apagado): el token se cancela con el job aún Running. La tarea ya puede ser de
    // otra réplica, que escribe en el mismo staging/{jobId}: borrarlo le rompería el ingest en curso.
    [Fact]
    public async Task ExecuteAsync_that_loses_its_lease_keeps_the_staging()
    {
        var (options, staging) = await RunCancelledMidEntityAsync("job-staging-lease", markJobCancelled: false);

        Assert.True(Directory.Exists(new IngestManifestStore(options).GetStagingRoot(staging)));
    }

    private async Task<(IOptions<AppOptions> Options, string JobId)> RunCancelledMidEntityAsync(string jobId, bool markJobCancelled)
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var pipelineId = "pipe-" + jobId;
        var (options, jobs) = SetUpPipelineAndJob(pipelineId, jobId);
        using var cts = new CancellationTokenSource();
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new()
            {
                ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z\n22222222-2222-2222-2222-222222222222,2026-06-08T10:05:00Z",
            },
            onLine: _ =>
            {
                if (markJobCancelled)
                {
                    jobs.Update(jobId, jobs.Get(jobId)! with { Status = JobStatus.Cancelled });
                }

                cts.Cancel();
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask(pipelineId, jobId), cts.Token));

        return (options, jobId);
    }

    // Una tabla que archivó una restauración (aún no existía en ese punto) ya no está en el estado:
    // tiene versiones y no tiene consolidado, pero se reconstruye desde los snapshots.
    [Fact]
    public async Task ExecuteAsync_rebuilds_a_table_that_a_restore_archived()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-archived", "job-archived");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));
        await portal.UploadParquetAsync(ParquetVersions.ParquetPath("pipe-archived", "good", "20261001T000000000Z"), new MemoryStream([1, 2, 3]));

        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal).ExecuteAsync(IngestTask("pipe-archived", "job-archived"));

        Assert.True(await portal.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-archived", "good")));
    }

    // Un Force reconstruye desde los snapshots que quedan en el lago: con CSV antiguos ya purgados el
    // consolidado nuevo puede traer menos historia. Se avisa (y la copia anterior queda como versión).
    [Fact]
    public async Task ExecuteAsync_force_that_shrinks_the_consolidated_warns_and_keeps_the_previous_as_a_version()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-shrink", "job-shrink");
        jobs.Update("job-shrink", jobs.Get("job-shrink")! with { Type = JobType.Force });
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));
        var previous = Path.Combine(_dataDir, "previous.parquet");
        await using (var file = File.Create(previous))
        {
            await ParquetMaterializer.WriteToStreamAsync(file, SimpleSchema("good"),
            [
                new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.UtcNow },
                new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.UtcNow },
            ]);
        }

        await ParquetVersions.PublishAsync(portal, "pipe-shrink", "good", previous, 2, "{}", new ParquetVersion(), DateTimeOffset.UtcNow);

        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal).ExecuteAsync(IngestTask("pipe-shrink", "job-shrink"));

        Assert.Contains(jobs.Get("job-shrink")!.Events,
            e => e.Level == EventLevel.Warning && e.Message.Contains("el consolidado nuevo tiene 1 filas y el anterior 2", StringComparison.Ordinal));
    }

    // Primera corrida (sin consolidado previo): la tabla destino está vacía y SQL carga el
    // consolidado; un delta sería una copia completa en disco que nadie lee.
    [Fact]
    public async Task ExecuteAsync_first_run_without_previous_consolidated_writes_no_delta()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-nodelta", "job-nodelta");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-nodelta", "job-nodelta"));

        var manifests = new IngestManifestStore(options);
        Assert.False(Assert.Single(manifests.Load("pipe-nodelta", "job-nodelta")!.Entities).HasDelta);
        Assert.False(File.Exists(manifests.GetDeltaPath("pipe-nodelta", "job-nodelta", "good")));
    }

    // El worker cae tras el ingest y antes de cerrar la tarea: al vencer el lease la misma tarea se
    // vuelve a ejecutar, ya sin snapshots nuevos. Si vaciara el manifest de su propio job, la etapa
    // SQL no mergearía nada y esas filas no llegarían nunca a SQL.
    [Fact]
    public async Task ExecuteAsync_rerun_of_the_same_job_keeps_its_manifest()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-rerun", "job-rerun");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var executor = CreateExecutor(options, jobs, adlsClient);

        await executor.ExecuteAsync(IngestTask("pipe-rerun", "job-rerun"));
        await executor.ExecuteAsync(IngestTask("pipe-rerun", "job-rerun"));

        var manifest = new IngestManifestStore(options).Load("pipe-rerun", "job-rerun")!;
        Assert.Equal("good", Assert.Single(manifest.Entities).Entity, ignoreCase: true);
        Assert.Equal(snapshot, manifest.LastProcessedSnapshot);
        Assert.Contains(jobs.Get("job-rerun")!.Events, e => e.Message.Contains("manifest", StringComparison.OrdinalIgnoreCase));
    }

    // Igual, pero entre los dos intentos se asienta un snapshot nuevo. Si el reintento lo ingiriera,
    // reescribiría el manifest solo con él y SQL mergearía solo ese delta: las filas del primer
    // intento quedarían en el consolidado sin llegar nunca a SQL. El snapshot nuevo es del siguiente job.
    [Fact]
    public async Task ExecuteAsync_rerun_with_a_new_snapshot_keeps_the_original_manifest()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string newSnapshot = "2026-06-08T11.00.00Z";
        const string currentFolder = "2026-06-08T12.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-rerun-new", "job-rerun-new");
        var snapshots = new List<string> { snapshot, currentFolder };
        var entitiesBySnapshot = new Dictionary<string, string[]> { [snapshot] = ["good"] };
        var adlsClient = new FakeAdlsClient(
            snapshots: snapshots,
            settledSnapshot: currentFolder,
            entitiesBySnapshot: entitiesBySnapshot,
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var executor = CreateExecutor(options, jobs, adlsClient);

        await executor.ExecuteAsync(IngestTask("pipe-rerun-new", "job-rerun-new"));
        snapshots.Insert(1, newSnapshot);
        entitiesBySnapshot[newSnapshot] = ["good"];
        await executor.ExecuteAsync(IngestTask("pipe-rerun-new", "job-rerun-new"));

        var manifest = new IngestManifestStore(options).Load("pipe-rerun-new", "job-rerun-new")!;
        Assert.Equal(snapshot, manifest.LastProcessedSnapshot);
        Assert.Equal(snapshot, Assert.Single(manifest.Entities).Snapshot);
        Assert.Equal(snapshot, new PipelineStateStore(options).GetOrCreate("pipe-rerun-new").LastProcessedSnapshot);
    }

    // El worker cayó tras guardar manifest y estado pero antes de escribir el Summary del job (p. ej.
    // durante la poda): la re-ejecución lo rehace desde el manifest en vez de dejarlo vacío.
    [Fact]
    public async Task ExecuteAsync_rerun_rebuilds_the_summary_the_crash_left_unwritten()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-resum", "job-resum");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var executor = CreateExecutor(options, jobs, adlsClient);
        await executor.ExecuteAsync(IngestTask("pipe-resum", "job-resum"));
        var crashed = jobs.Get("job-resum")!;
        jobs.Update(crashed.Id, crashed with { Summary = new Dictionary<string, object?>(), Entities = [] });

        await executor.ExecuteAsync(IngestTask("pipe-resum", "job-resum"));

        var job = jobs.Get("job-resum")!;
        Assert.Equal(1, JobSummary.GetInt(job, "entities"));
        Assert.Equal("good", Assert.Single(job.Entities).Entity, ignoreCase: true);
    }

    // Valores del CSV que no se leen con el tipo de su columna: se cargan como NULL, pero la tabla
    // lo dice y el job queda en Partial. El snapshot sí se da por procesado (reintentarlo daría lo
    // mismo y bloquearía el pipeline).
    [Fact]
    public async Task ExecuteAsync_unreadable_csv_values_leave_the_job_partial_and_still_advance()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-unreadable", "job-unreadable");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new()
            {
                ["good"] = """
                    11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z
                    22222222-2222-2222-2222-222222222222,ayer
                    """,
            });

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-unreadable", "job-unreadable"));

        var job = jobs.Get("job-unreadable")!;
        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Contains("SinkModifiedOn: 1", Assert.Single(job.Entities).Message);
        Assert.Contains(job.Events, e => e.Level == EventLevel.Warning && e.Message.Contains("'ayer'", StringComparison.Ordinal));
        Assert.Equal(1, JobSummary.GetInt(job, "unreadableValues"));
        Assert.Equal(snapshot, new PipelineStateStore(options).GetOrCreate("pipe-unreadable").LastProcessedSnapshot);
    }

    // Un ingest que termina en Partial o Error avisa por el webhook, como ya hacía la etapa SQL. Antes
    // solo quedaba en el detalle del job.
    [Fact]
    public async Task ExecuteAsync_a_partial_ingest_sends_a_pipeline_failure_alert()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-alert", "job-alert");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good", "bad"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        var webhook = new Sluice.Portal.Tests.Fakes.RecordingWebhookHandler();
        var alertOptions = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = "https://hook.example/ingest" });
        var alerts = new AlertService(alertOptions, new SettingsStore(alertOptions), NullLogger<AlertService>.Instance,
            new Sluice.Portal.Tests.Fakes.RecordingHttpClientFactory(webhook));

        await CreateExecutor(options, jobs, adlsClient, alerts: alerts).ExecuteAsync(IngestTask("pipe-alert", "job-alert"));

        Assert.Equal(JobStatus.Partial, jobs.Get("job-alert")!.Status);
        var alert = Assert.Single(webhook.Bodies);
        Assert.Contains("pipeline.failure", alert);
        Assert.Contains("\"stage\":\"ingest\"", alert);
        Assert.Contains("bad", alert);
        // Parte de las tablas cargó: es un aviso, no un fallo.
        Assert.Contains("\"status\":\"warning\"", alert);
    }

    // Un snapshot cerrado pero incompleto para el ingest antes de marcarlo: lo anterior se procesa, el
    // estado queda en el último íntegro y el snapshot que frena queda anotado para que el scheduler avise.
    [Fact]
    public async Task ExecuteAsync_stops_at_an_incomplete_snapshot_and_records_it_in_the_state()
    {
        const string first = "2026-06-08T10.00.00Z";
        const string broken = "2026-06-08T11.00.00Z";
        const string currentFolder = "2026-06-08T12.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-inc", "job-inc");
        var adlsClient = new FakeAdlsClient(
            snapshots: [first, broken, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [first] = ["good"], [broken] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        adlsClient.Incomplete.Add(broken);

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-inc", "job-inc"));

        var state = new PipelineStateStore(options).GetOrCreate("pipe-inc");
        Assert.Equal(first, state.LastProcessedSnapshot);
        Assert.Equal(broken, state.IncompleteSnapshot!.Name);
        Assert.Null(state.IncompleteSnapshot.LastAlertedAt);
        var job = jobs.Get("job-inc")!;
        Assert.Contains(job.Events, e => e.Level == EventLevel.Warning && e.Message.Contains($"Stopping at snapshot {broken}"));
        Assert.Equal(1, JobSummary.GetInt(job, "snapshotsProcessed"));
    }

    // Mientras sea el mismo snapshot se conserva desde cuándo frena (y la última alerta); cuando por fin
    // se procesa, la marca desaparece y el aviso queda rearmado.
    [Fact]
    public async Task ExecuteAsync_keeps_the_incomplete_mark_while_the_same_snapshot_and_clears_it_when_processed()
    {
        const string broken = "2026-06-08T11.00.00Z";
        const string currentFolder = "2026-06-08T12.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-inc2", "job-inc2");
        var stateStore = new PipelineStateStore(options);
        var since = new DateTimeOffset(2026, 6, 8, 11, 30, 0, TimeSpan.Zero);
        var alerted = since.AddHours(1);
        stateStore.Save(new PipelineState
        {
            PipelineId = "pipe-inc2",
            IncompleteSnapshot = new IncompleteSnapshot { Name = broken, FirstSeenAt = since, LastAlertedAt = alerted },
        });
        var adlsClient = new FakeAdlsClient(
            snapshots: [broken, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [broken] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        adlsClient.Incomplete.Add(broken);

        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-inc2", "job-inc2"));

        Assert.Equal(new IncompleteSnapshot { Name = broken, FirstSeenAt = since, LastAlertedAt = alerted }, stateStore.GetOrCreate("pipe-inc2").IncompleteSnapshot);

        adlsClient.Incomplete.Clear();
        jobs.Create(new Job { Id = "job-inc3", PipelineId = "pipe-inc2", Type = JobType.Incremental, Status = JobStatus.Running, CurrentStage = PipelineStage.Ingest });
        await CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-inc2", "job-inc3"));

        var state = stateStore.GetOrCreate("pipe-inc2");
        Assert.Equal(broken, state.LastProcessedSnapshot);
        Assert.Null(state.IncompleteSnapshot);
    }

    // Con settings.json ilegible no se poda: los días por defecto podrían borrar versiones que el
    // ajuste guardado conserva. El job lo dice.
    [Fact]
    public async Task ExecuteAsync_with_unreadable_settings_skips_pruning_and_says_so()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-badsettings", "job-badsettings");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{ no es json");
        // Dos versiones de hace más de 7 días: con los días por defecto la poda borraría la más vieja.
        var portal = new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet"));
        string? oldest = null;
        foreach (var daysAgo in new[] { 30, 20 })
        {
            var archivedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo);
            await portal.UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath("pipe-badsettings", "old"), new MemoryStream([1, 2, 3]));
            var id = await ParquetVersions.ArchiveCurrentAsync(portal, "pipe-badsettings", "old", new ParquetVersion
            {
                PipelineSnapshot = archivedAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture),
            }, archivedAt);
            oldest ??= id;
        }

        await CreateExecutor(options, jobs, adlsClient, parquetStore: portal, settings: new SettingsStore(options)).ExecuteAsync(IngestTask("pipe-badsettings", "job-badsettings"));

        var job = jobs.Get("job-badsettings")!;
        Assert.Contains(job.Events, e => e.Level == EventLevel.Warning && e.Message.Contains("no se podan las versiones del parquet"));
        Assert.Equal(snapshot, new PipelineStateStore(options).GetOrCreate("pipe-badsettings").LastProcessedSnapshot);
        Assert.True(await portal.ParquetExistsAsync(ParquetVersions.ParquetPath("pipe-badsettings", "old", oldest!)));
    }

    // El estado del pipeline es el commit del ingest: si el manifest no llega a guardarse, el
    // snapshot no se da por procesado y la siguiente ejecución lo vuelve a leer. Al revés, el
    // reintento vería el estado ya avanzado, ningún manifest, y SQL no recibiría esas filas.
    [Fact]
    public async Task ExecuteAsync_does_not_advance_the_state_when_the_manifest_cannot_be_saved()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-nomanifest", "job-nomanifest");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "11111111-1111-1111-1111-111111111111,2026-06-08T10:00:00Z" });
        // Una carpeta con el nombre del manifest hace fallar su escritura.
        Directory.CreateDirectory(new IngestManifestStore(options).GetManifestPath("pipe-nomanifest", "job-nomanifest"));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            CreateExecutor(options, jobs, adlsClient).ExecuteAsync(IngestTask("pipe-nomanifest", "job-nomanifest")));

        Assert.Null(new PipelineStateStore(options).GetOrCreate("pipe-nomanifest").LastProcessedSnapshot);
    }

    private (IOptions<AppOptions> Options, JobService Jobs) SetUpPipelineAndJob(string pipelineId, string jobId)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(options).Save(new Pipeline
        {
            Id = pipelineId,
            Name = "Sales",
            SourceId = "src-1",
            DestinationId = "dst-1",
            Enabled = true,
        });

        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        return (options, jobs);
    }

    private static IngestExecutor CreateExecutor(
        IOptions<AppOptions> options, JobService jobs, IAdlsClient adlsClient, JobProgressStore? progress = null, IParquetStore? parquetStore = null,
        AlertService? alerts = null, SettingsStore? settings = null)
    {
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        return new IngestExecutor(
            jobs,
            TestPipelines.Create(options, new PipelineStore(options), connections),
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new SingleAdlsClientFactory(adlsClient, parquetStore),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance,
            progress,
            alerts,
            settings);
    }

    private static PipelineTask IngestTask(string pipelineId, string jobId) => new()
    {
        Id = $"task-{jobId}-ingest",
        JobId = jobId,
        PipelineId = pipelineId,
        Stage = PipelineStage.Ingest,
    };

    private static CdmEntitySchema SimpleSchema(string entity) => new()
    {
        EntityName = entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
        ],
    };

    // parquetStore: el almacén que devuelve la factoría (p. ej. el disco del portal); por defecto,
    // el propio cliente, como un origen ADLS que guarda el Parquet en su container.
    // Un incremental consolida leyendo cada fuente dos veces. El consolidado previo en ADLS se bajaba
    // entero en cada pasada: dos descargas completas de la tabla por ejecución para integrar unas
    // pocas filas. Ahora se descarga una vez a staging y las dos pasadas leen ese fichero.
    [Fact]
    public async Task ExecuteAsync_downloads_the_previous_consolidated_only_once()
    {
        const string snapshot = "2026-06-08T10.00.00Z";
        const string currentFolder = "2026-06-08T11.00.00Z";
        var (options, jobs) = SetUpPipelineAndJob("pipe-once", "job-once");
        var adlsClient = new FakeAdlsClient(
            snapshots: [snapshot, currentFolder],
            settledSnapshot: currentFolder,
            entitiesBySnapshot: new() { [snapshot] = ["good"] },
            schemaByEntity: new() { ["good"] = SimpleSchema("good") },
            csvByEntity: new() { ["good"] = "33333333-3333-3333-3333-333333333333,2026-06-08T10:00:00Z" });
        var remote = new CountingParquetStore(new LocalParquetStore(Path.Combine(options.Value.DataDir, "parquet")));
        var previous = Path.Combine(_dataDir, "previous-once.parquet");
        await using (var file = File.Create(previous))
        {
            await ParquetMaterializer.WriteToStreamAsync(file, SimpleSchema("good"),
            [
                new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.UtcNow.AddDays(-1) },
                new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.UtcNow.AddDays(-1) },
            ]);
        }

        await ParquetVersions.PublishAsync(remote, "pipe-once", "good", previous, 2, "{}", new ParquetVersion(), DateTimeOffset.UtcNow);
        var consolidated = IngestManifestStore.GetConsolidatedBlobPath("pipe-once", "good");
        remote.Opened.Clear();

        await CreateExecutor(options, jobs, adlsClient, parquetStore: remote).ExecuteAsync(IngestTask("pipe-once", "job-once"));

        Assert.Equal(1, remote.Opened.Count(path => path == consolidated));
        Assert.Equal(3, await remote.CountParquetRowsAsync(consolidated));
    }

    // Un almacén "remoto" (no es LocalParquetStore) que cuenta qué ficheros se abren para leer.
    private sealed class CountingParquetStore(IParquetStore inner) : IParquetStore
    {
        public List<string> Opened { get; } = [];

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => inner.UploadParquetAsync(blobPath, content, cancellationToken);

        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            Opened.Add(blobPath);
            return inner.OpenParquetReadAsync(blobPath, cancellationToken);
        }

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ParquetExistsAsync(blobPath, cancellationToken);
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => inner.DeleteParquetAsync(blobPath, cancellationToken);
        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListParquetAsync(prefix, cancellationToken);
        public Task<long> CountParquetRowsAsync(string blobPath, bool excludeDeleteRows = false, CancellationToken cancellationToken = default) => inner.CountParquetRowsAsync(blobPath, excludeDeleteRows, cancellationToken);
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => inner.UploadTextAsync(blobPath, content, cancellationToken);
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ReadTextAsync(blobPath, cancellationToken);
        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) => inner.MoveAsync(fromPath, toPath, cancellationToken);
    }

    // Un almacén "remoto" (no es LocalParquetStore) que deja inyectar un fallo antes de comprobar si
    // existe un fichero o de renombrarlo.
    private sealed class HookedParquetStore(IParquetStore inner) : IParquetStore
    {
        public Action<string>? OnExists { get; init; }

        public Action<string, string>? OnMove { get; init; }

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => inner.UploadParquetAsync(blobPath, content, cancellationToken);
        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) => inner.OpenParquetReadAsync(blobPath, cancellationToken);

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            OnExists?.Invoke(blobPath);
            return inner.ParquetExistsAsync(blobPath, cancellationToken);
        }

        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => inner.DeleteParquetAsync(blobPath, cancellationToken);
        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListParquetAsync(prefix, cancellationToken);
        public Task<long> CountParquetRowsAsync(string blobPath, bool excludeDeleteRows = false, CancellationToken cancellationToken = default) => inner.CountParquetRowsAsync(blobPath, excludeDeleteRows, cancellationToken);
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => inner.UploadTextAsync(blobPath, content, cancellationToken);
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ReadTextAsync(blobPath, cancellationToken);

        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default)
        {
            OnMove?.Invoke(fromPath, toPath);
            return inner.MoveAsync(fromPath, toPath, cancellationToken);
        }
    }

    internal sealed class SingleAdlsClientFactory(IAdlsClient client, IParquetStore? parquetStore = null) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(parquetStore ?? (IParquetStore)client);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    // Fake mínimo de IAdlsClient + IParquetStore (misma interfaz de origen y de destino del
    // parquet en este cliente, igual que el AdlsClient real): basta para ejercitar el flujo
    // completo de IngestExecutor sin ADLS real. Un solo snapshot procesable, dos entidades.
    internal sealed class FakeAdlsClient(
        IReadOnlyList<string> snapshots,
        string settledSnapshot,
        Dictionary<string, string[]> entitiesBySnapshot,
        Dictionary<string, CdmEntitySchema> schemaByEntity,
        Dictionary<string, string> csvByEntity,
        IEnumerable<(string Snapshot, string Entity)>? failCsvFor = null,
        Action<int>? onLine = null,
        IEnumerable<string>? failListEntitiesFor = null) : IAdlsClient, IParquetStore
    {
        private readonly HashSet<(string Snapshot, string Entity)> _failCsvFor = new(failCsvFor ?? []);
        private readonly HashSet<string> _failListEntitiesFor = new(failListEntitiesFor ?? []);

        private readonly ConcurrentDictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(settledSnapshot);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots);

        // Snapshots cerrados pero con el volcado a medias.
        public HashSet<string> Incomplete { get; } = [];

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(Incomplete.Contains(snapshot)
                ? new SnapshotIntegrity(false, null, $"Snapshot '{snapshot}' has no non-empty CSV in any entity.")
                : new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            _failListEntitiesFor.Contains(snapshot)
                ? throw new InvalidOperationException($"simulated listing failure in snapshot '{snapshot}'")
                : Task.FromResult<IReadOnlyList<string>>(entitiesBySnapshot.GetValueOrDefault(snapshot, []));

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            schemaByEntity.TryGetValue(entity, out var schema)
                ? Task.FromResult(schema)
                : throw new InvalidOperationException($"simulated schema failure for '{entity}'");

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_failCsvFor.Contains((snapshot, entity)))
            {
                // Simula el OutOfMemoryException al leer un CSV de
                // snapshot demasiado grande — el punto del test es verificar que el fallo en ESTE
                // snapshot no quede invisible si la entidad tiene éxito en otro.
                throw new OutOfMemoryException($"simulated OOM reading '{entity}' in snapshot '{snapshot}'");
            }

            if (!csvByEntity.TryGetValue(entity, out var csv))
            {
                throw new NotSupportedException($"no csv seeded for '{entity}'");
            }

            var lines = csv.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                onLine?.Invoke(i);
                yield return lines[i];
                await Task.Yield();
            }
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            content.CopyTo(ms);
            _blobs[blobPath] = ms.ToArray();
            return Task.CompletedTask;
        }

        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(_blobs[blobPath]));

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_blobs.ContainsKey(blobPath));

        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            _blobs.TryRemove(blobPath, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ParquetArtifact>>([]);

        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default)
        {
            _blobs[blobPath] = System.Text.Encoding.UTF8.GetBytes(content);
            return Task.CompletedTask;
        }

        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_blobs.TryGetValue(blobPath, out var bytes) ? System.Text.Encoding.UTF8.GetString(bytes) : null);
    }
}
