using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Analytics;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// La página Analítica leía enteros hasta 200 job.json (con todas sus tablas y eventos) en cada carga,
// para quedarse con el estado, las fechas, el tipo y el resumen. Ahora lee solo eso, y lo que muestra
// tiene que ser lo mismo: los valores esperados de aquí se fijaron con el cálculo anterior.
public sealed class AnalyticsSnapshotLightReadTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-snapshot-light-" + Guid.NewGuid().ToString("N"));
    private readonly JobStore _store;
    private readonly JobService _jobs;

    public AnalyticsSnapshotLightReadTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _store = new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        _jobs = new JobService(_store);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void The_snapshot_of_all_pipelines_is_the_same_as_before()
    {
        SeedMixedJobs();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var snapshot = new AnalyticsService(_jobs, null!, null!).GetSnapshot();

        // 206 jobs sembrados: solo cuentan los 200 más recientes.
        Assert.Equal(200, snapshot.TotalJobs);
        Assert.Equal(98.5, snapshot.SuccessRatePct);
        Assert.Equal(1.23, snapshot.CurrentMaxDivergencePct);
        Assert.Equal(
            [new("Running", 1), new("Ok", 194), new("Partial", 2), new("Error", 1), new("Blocked", 1), new("Cancelled", 1)],
            snapshot.StatusDistribution);
        Assert.Equal(14, snapshot.JobsPerDay.Count);
        Assert.All(snapshot.JobsPerDay.Take(6), day => Assert.Equal((0, 0, 0), (day.Success, day.Error, day.Total)));
        Assert.Equal(
            [
                new(today.AddDays(-7), 0, 0, 1),
                new(today.AddDays(-6), 0, 0, 1),
                new(today.AddDays(-5), 0, 1, 1),
                new(today.AddDays(-4), 1, 0, 1),
                new(today.AddDays(-3), 1, 0, 1),
                new(today.AddDays(-2), 1, 0, 1),
                new(today.AddDays(-1), 2, 1, 3),
                new(today, 0, 0, 1),
            ],
            snapshot.JobsPerDay.Skip(6));
        Assert.Equal(
            [new("pipe-a", 1500), new("pipe-b", 300), new("pipe-fill", 189)],
            snapshot.MergedRowsByPipeline);
        Assert.Equal(
            [new(Noon().AddDays(-7), 2.5), new(Noon().AddDays(-3), 0.5), new(Noon().AddDays(-2), 1.23)],
            snapshot.DivergenceOverTime);
        Assert.Equal(
            [new("Incremental", 5.04), new("Force", 20), new("Reconcile", 9)],
            snapshot.AvgDurationByType);
    }

    [Fact]
    public void The_snapshot_of_one_pipeline_is_the_same_as_before()
    {
        SeedMixedJobs();

        var snapshot = new AnalyticsService(_jobs, null!, null!).GetSnapshot("pipe-a");

        Assert.Equal(9, snapshot.TotalJobs);
        Assert.Equal(57.1, snapshot.SuccessRatePct);
        Assert.Equal(1.23, snapshot.CurrentMaxDivergencePct);
        Assert.Equal([new("pipe-a", 1500)], snapshot.MergedRowsByPipeline);
        Assert.Equal(
            [new("Incremental", 6), new("Force", 20), new("Reconcile", 9)],
            snapshot.AvgDurationByType);
    }

    // Ningún job se lee entero para pintar la página.
    [Fact]
    public void The_snapshot_reads_no_job_in_full()
    {
        var jobs = new CountingJobService(_jobs);
        for (var i = 0; i < 3; i++)
        {
            jobs.Create(Job($"job-{i}", "pipe-a", Noon().AddDays(-i), JobType.Incremental, JobStatus.Ok, 5, new() { ["sqlMergedRows"] = 10L }));
        }

        var snapshot = new AnalyticsService(jobs, null!, null!).GetSnapshot();

        Assert.Equal(3, snapshot.TotalJobs);
        Assert.Equal([new("pipe-a", 30)], snapshot.MergedRowsByPipeline);
        Assert.Equal(0, jobs.FullJobsRead);
        Assert.Equal(3, jobs.HeadersRead);
    }

    // La lectura real no materializa las tablas ni los eventos: un job.json cuyas tablas y eventos no
    // se pueden leer como tales (y con campos que el portal no conoce) da su cabecera, también por
    // JobService, mientras que leerlo entero falla.
    [Fact]
    public void The_header_of_a_job_is_read_without_its_tables_and_events()
    {
        var startedAt = Noon().AddDays(-1);
        var job = Job("job-raw", "pipe-a", startedAt, JobType.Force, JobStatus.Partial, 9, new() { ["maxDivergencePct"] = 0.75, ["sqlMergedRows"] = 42L });
        var node = JsonNode.Parse(JsonSerializer.Serialize(job, JsonDefaults.Options))!.AsObject();
        node["campoDesconocido"] = new JsonObject { ["anidado"] = new JsonArray(1, 2, 3) };
        node["events"] = new JsonArray(new JsonObject { ["at"] = "esto no es una fecha" });
        node["entities"] = new JsonArray(new JsonObject { ["csvRows"] = "tampoco un número" });
        File.WriteAllText(Path.Combine(_dataDir, "jobs", "job-raw.json"), node.ToJsonString(JsonDefaults.Options));

        Assert.Throws<JsonException>(() => _store.GetById("job-raw"));
        foreach (var header in new[] { _store.GetHeader("job-raw"), ((IJobService)_jobs).GetHeader("job-raw") })
        {
            Assert.NotNull(header);
            Assert.Equal(
                ("pipe-a", JobType.Force, JobStatus.Partial, startedAt, (DateTimeOffset?)startedAt.AddMinutes(9)),
                (header.PipelineId, header.Type, header.Status, header.StartedAt, header.FinishedAt));
            Assert.Equal(0.75, ((JsonElement)header.Summary["maxDivergencePct"]!).GetDouble());
            Assert.Equal(42, ((JsonElement)header.Summary["sqlMergedRows"]!).GetInt64());
        }

        Assert.Null(_store.GetHeader("no-existe"));
        Assert.Null(_store.GetHeader("../fuera"));
    }

    // Un job.json sin fecha de inicio (editado a mano o importado) cuenta como iniciado ahora, igual
    // que al leerlo entero: entra en el día de hoy y en la serie de divergencia.
    [Fact]
    public void A_job_without_start_date_counts_as_started_now()
    {
        var job = Job("job-nostart", "pipe-a", Noon(), JobType.Reconcile, JobStatus.Ok, 5, new() { ["maxDivergencePct"] = 9.99 });
        var node = JsonNode.Parse(JsonSerializer.Serialize(job, JsonDefaults.Options))!.AsObject();
        Assert.True(node.Remove("startedAt"));
        File.WriteAllText(Path.Combine(_dataDir, "jobs", "job-nostart.json"), node.ToJsonString(JsonDefaults.Options));
        var before = DateTimeOffset.UtcNow;

        var snapshot = new AnalyticsService(_jobs, null!, null!).GetSnapshot();

        var after = DateTimeOffset.UtcNow;
        Assert.InRange(_store.GetHeader("job-nostart")!.StartedAt, before, DateTimeOffset.UtcNow);
        Assert.Equal(9.99, snapshot.CurrentMaxDivergencePct);
        Assert.InRange(Assert.Single(snapshot.DivergenceOverTime).At, before, after);
        Assert.Equal(1, snapshot.JobsPerDay.Sum(day => day.Total));
    }

    // Estados, tipos y resúmenes distintos, un Partial y un Running sin terminar, una divergencia
    // guardada como texto, otro pipeline, un job fuera de los 14 días y más de 200 jobs en total.
    private void SeedMixedJobs()
    {
        var noon = Noon();
        _jobs.Create(Job("a1", "pipe-a", noon.AddDays(-1), JobType.Incremental, JobStatus.Ok, 10, new() { ["sqlMergedRows"] = 1000L }));
        _jobs.Create(Job("a2", "pipe-a", noon.AddDays(-1).AddHours(1), JobType.Incremental, JobStatus.Error, 4, new() { ["sqlMergedRows"] = 0L }));
        _jobs.Create(Job("a3", "pipe-a", noon.AddDays(-2), JobType.Reconcile, JobStatus.Ok, 6, new() { ["maxDivergencePct"] = 1.234 }));
        _jobs.Create(Job("a4", "pipe-a", noon.AddDays(-3), JobType.Force, JobStatus.Ok, 20, new() { ["maxDivergencePct"] = 0.5, ["sqlMergedRows"] = 500L }));
        _jobs.Create(Job("a5", "pipe-a", noon, JobType.Incremental, JobStatus.Partial, null, new()));
        _jobs.Create(Job("a6", "pipe-a", noon.AddDays(-4), JobType.Incremental, JobStatus.Partial, 5, new()));
        _jobs.Create(Job("a7", "pipe-a", noon.AddDays(-5), JobType.Incremental, JobStatus.Blocked, 5, new()));
        _jobs.Create(Job("a8", "pipe-a", noon.AddDays(-6), JobType.Incremental, JobStatus.Running, null, new()));
        _jobs.Create(Job("a9", "pipe-a", noon.AddDays(-7), JobType.Reconcile, JobStatus.Cancelled, 12, new() { ["maxDivergencePct"] = "2.5" }));
        _jobs.Create(Job("b1", "pipe-b", noon.AddDays(-1).AddHours(2), JobType.Incremental, JobStatus.Ok, 8, new() { ["sqlMergedRows"] = 300L }));
        _jobs.Create(Job("old", "pipe-b", noon.AddDays(-20), JobType.Incremental, JobStatus.Ok, 5, new()));
        for (var i = 0; i < 195; i++)
        {
            _jobs.Create(Job($"fill-{i:D3}", "pipe-fill", noon.AddDays(-30).AddHours(-i), JobType.Incremental, JobStatus.Ok, 5, new() { ["sqlMergedRows"] = 1L }));
        }
    }

    // Mediodía UTC de hoy: los días sembrados no dependen de la hora a la que corre el test.
    private static DateTimeOffset Noon() => new(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);

    private static Job Job(string id, string pipelineId, DateTimeOffset startedAt, JobType type, JobStatus status, int? minutes, Dictionary<string, object?> summary) => new()
    {
        Id = id,
        PipelineId = pipelineId,
        Type = type,
        Status = status,
        StartedAt = startedAt,
        FinishedAt = minutes is { } m ? startedAt.AddMinutes(m) : null,
        Entities = [new JobEntityResult { Entity = "account", CsvRows = 10, SqlRows = 100, Status = "ok" }],
        Events = [new JobEvent { At = startedAt, Message = "inicio" }],
        Summary = summary,
    };

    // Cuenta los jobs leídos enteros (Get y List) y, aparte, las lecturas de cabecera; el índice no
    // cuenta.
    private sealed class CountingJobService(IJobService inner) : IJobService
    {
        private int _fullJobsRead;
        private int _headersRead;

        public int FullJobsRead => _fullJobsRead;

        public int HeadersRead => _headersRead;

        public JobHeader? GetHeader(string id)
        {
            Interlocked.Increment(ref _headersRead);
            return inner.GetHeader(id);
        }

        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null)
        {
            var jobs = inner.List(page, pageSize, pipelineId, status, range);
            Interlocked.Add(ref _fullJobsRead, jobs.Count);
            return jobs;
        }

        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => inner.Count(pipelineId, status, range);

        public IReadOnlyList<Job> ListRunning() => inner.ListRunning();

        public IReadOnlyList<JobIndexEntry> ListIndex(string pipelineId) => inner.ListIndex(pipelineId);

        public IReadOnlyList<JobIndexEntry> ListIndex(string? pipelineId, JobStatus? status, DateRange? range) => inner.ListIndex(pipelineId, status, range);

        public Job? Get(string id)
        {
            Interlocked.Increment(ref _fullJobsRead);
            return inner.Get(id);
        }

        public Job Create(Job job) => inner.Create(job);

        public Job? Update(string id, Job job) => inner.Update(id, job);

        public void AppendEvent(string jobId, EventLevel level, string message) => inner.AppendEvent(jobId, level, message);
    }
}
