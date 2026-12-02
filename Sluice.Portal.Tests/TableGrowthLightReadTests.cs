using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Analytics;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// R1 de rendimiento: la analítica de una tabla leía entero cada job.json de la ventana (con todas sus
// tablas y eventos) para quedarse con la fecha y la entrada de esa tabla. Ahora lee solo eso, y el
// resultado tiene que ser el mismo que daba el cálculo anterior, copiado aquí como referencia.
public sealed class TableGrowthLightReadTests : IDisposable
{
    private const string PipelineId = "pipe-eq";
    private const string Entity = "account";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-growth-light-" + Guid.NewGuid().ToString("N"));
    private readonly JobService _jobs;

    public TableGrowthLightReadTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _jobs = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir })));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    public static TheoryData<string?, int> Zones => new()
    {
        { null, 90 },
        { null, 30 },
        { "Pacific/Kiritimati", 90 },
        { "Pacific/Pago_Pago", 90 },
        { "Pacific/Pago_Pago", 30 },
    };

    [Theory]
    [MemberData(nameof(Zones))]
    public void The_report_is_the_same_as_before(string? zoneId, int days)
    {
        SeedMixedJobs();
        var zone = zoneId is null ? null : TimeZoneInfo.FindSystemTimeZoneById(zoneId);

        var expected = ReferenceTableGrowth(_jobs, PipelineId, Entity, days, zone);
        var actual = new AnalyticsService(_jobs, null!, null!).GetTableGrowth(PipelineId, Entity, days, zone);

        // La siembra da varios días y varios jobs por día: la comparación no es trivial.
        Assert.True(expected.Growth.Count >= 3, $"Solo {expected.Growth.Count} puntos de crecimiento.");
        Assert.True(expected.DailyLoad.Count >= 3, $"Solo {expected.DailyLoad.Count} días de carga.");
        Assert.Equal(expected.PipelineId, actual.PipelineId);
        Assert.Equal(expected.Entity, actual.Entity);
        Assert.Equal(expected.Days, actual.Days);
        Assert.Equal(expected.Growth, actual.Growth);
        Assert.Equal(expected.DailyLoad, actual.DailyLoad);
        Assert.Equal(expected.TopSpikeDays, actual.TopSpikeDays);
        Assert.Equal(expected.CurrentRowCount, actual.CurrentRowCount);
        Assert.Equal(expected.TotalRowsLoadedInWindow, actual.TotalRowsLoadedInWindow);
    }

    // Un job.json con miles de eventos y con campos que el portal no conoce (en el job y en sus
    // tablas) se lee sin romper, y solo con la fecha y las filas por tabla.
    [Fact]
    public void A_job_with_a_huge_events_block_and_unknown_fields_is_read()
    {
        var startedAt = Noon().AddDays(-1);
        WriteHugeJobWithUnknownFields("job-huge", startedAt, sqlRows: 200, csvRows: 50);

        var rows = new JobStore(Options.Create(new AppOptions { DataDir = _dataDir })).GetTableRows("job-huge");

        Assert.NotNull(rows);
        Assert.Equal(startedAt, rows.StartedAt);
        var entry = Assert.Single(rows.Entities);
        Assert.Equal((Entity, 50, (int?)200), (entry.Entity, entry.CsvRows, entry.SqlRows));

        var report = new AnalyticsService(_jobs, null!, null!).GetTableGrowth(PipelineId, Entity);
        Assert.Equal(200, report.CurrentRowCount);
        Assert.Equal(50, report.TotalRowsLoadedInWindow);
    }

    // Un job ilegible o a medio escribir se salta, como antes: no tumba la analítica.
    [Fact]
    public void An_unreadable_or_half_written_job_is_skipped()
    {
        _jobs.Create(Job("job-good", Noon().AddDays(-1), JobType.Incremental, JobStatus.Ok, Row(Entity, 100, 10)));
        WriteHalfWrittenJob("job-half", Noon().AddDays(-1).AddHours(1));
        File.WriteAllText(Path.Combine(_dataDir, "jobs", "job-garbage.json"), "esto no es json");

        var report = new AnalyticsService(_jobs, null!, null!).GetTableGrowth(PipelineId, Entity);

        Assert.Equal(100, report.CurrentRowCount);
        Assert.Equal(10, report.TotalRowsLoadedInWindow);
    }

    // Días con varios jobs, de distintos tipos y estados, jobs sin la tabla, la tabla con otra
    // capitalización o repetida, SqlRows nulo, CsvRows 0, dos jobs a la misma hora, horas que cambian
    // de día según la zona, jobs fuera de la ventana o de otro pipeline y jobs ilegibles.
    private void SeedMixedJobs()
    {
        var noon = Noon();
        _jobs.Create(Job("j01", noon.AddDays(-6), JobType.Incremental, JobStatus.Ok, Row(Entity, 100, 10)));
        _jobs.Create(Job("j02", noon.AddDays(-6).AddHours(3), JobType.Force, JobStatus.Error, Row(Entity, null, 5)));
        _jobs.Create(Job("j03", noon.AddDays(-5), JobType.Reconcile, JobStatus.Ok));
        _jobs.Create(Job("j04", noon.AddDays(-5).AddHours(1), JobType.Incremental, JobStatus.Partial, Row("contact", 7000, 700)) with { FinishedAt = null });
        _jobs.Create(Job("j05", noon.AddDays(-5).AddHours(2), JobType.Incremental, JobStatus.Running, Row("ACCOUNT", 150, 20), Row("contact", 7100, 100)) with { FinishedAt = null });
        _jobs.Create(Job("j06", noon.AddDays(-4), JobType.ResyncTable, JobStatus.Cancelled, Row(Entity, 160, 0), Row(Entity, 999, 999)));
        _jobs.Create(Job("j07", noon.AddDays(-4).AddHours(11.5), JobType.Incremental, JobStatus.Ok, Row(Entity, 170, 7)));
        _jobs.Create(Job("j08", noon.AddDays(-3).AddHours(-1.5), JobType.Incremental, JobStatus.Ok, Row(Entity, 175, 3)));
        _jobs.Create(Job("j09", noon.AddDays(-3), JobType.Incremental, JobStatus.Ok, Row(Entity, 180, 4)));
        _jobs.Create(Job("j10", noon.AddDays(-3), JobType.ReloadFromParquet, JobStatus.Partial, Row(Entity, 181, 6)));
        _jobs.Create(Job("j11", noon.AddDays(-2), JobType.Diff, JobStatus.Blocked, Row(Entity, 190, 1)));
        _jobs.Create(Job("j12", noon.AddDays(-45), JobType.Incremental, JobStatus.Ok, Row(Entity, 120, 2)));
        _jobs.Create(Job("j-old", noon.AddDays(-200), JobType.Incremental, JobStatus.Ok, Row(Entity, 1, 1)));
        _jobs.Create(Job("j-other", noon.AddDays(-1), JobType.Incremental, JobStatus.Ok, Row(Entity, 5000, 5000)) with { PipelineId = "pipe-other" });
        WriteHugeJobWithUnknownFields("j13", noon.AddDays(-1), sqlRows: 200, csvRows: 50);
        WriteHalfWrittenJob("j-half", noon.AddDays(-1).AddHours(2));
    }

    // Mediodía UTC de hoy: las horas sembradas quedan lejos del corte de la ventana.
    private static DateTimeOffset Noon() => new(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);

    private static JobEntityResult Row(string entity, int? sqlRows, int csvRows) =>
        new() { Entity = entity, SqlRows = sqlRows, CsvRows = csvRows, Status = "ok" };

    private static Job Job(string id, DateTimeOffset startedAt, JobType type, JobStatus status, params JobEntityResult[] entities) => new()
    {
        Id = id,
        PipelineId = PipelineId,
        Type = type,
        Status = status,
        StartedAt = startedAt,
        FinishedAt = startedAt.AddMinutes(5),
        Entities = [.. entities],
        Events = [new JobEvent { At = startedAt, Message = "inicio" }],
    };

    private void WriteHugeJobWithUnknownFields(string id, DateTimeOffset startedAt, int sqlRows, int csvRows)
    {
        var job = Job(id, startedAt, JobType.Incremental, JobStatus.Ok, Row(Entity, sqlRows, csvRows)) with
        {
            Events = Enumerable.Range(0, 20_000)
                .Select(i => new JobEvent { At = startedAt.AddSeconds(i), Message = $"evento {i} " + new string('x', 200) })
                .ToList(),
        };
        var node = JsonNode.Parse(JsonSerializer.Serialize(job, JsonDefaults.Options))!.AsObject();
        node["campoDesconocido"] = new JsonObject { ["anidado"] = new JsonArray(1, 2, 3), ["texto"] = "x" };
        node["entities"]![0]!.AsObject()["otroCampoDesconocido"] = new JsonArray(new JsonObject { ["a"] = 1 });
        File.WriteAllText(Path.Combine(_dataDir, "jobs", id + ".json"), node.ToJsonString(JsonDefaults.Options));
    }

    // Cortado a la mitad, como un job.json que otro proceso está escribiendo.
    private void WriteHalfWrittenJob(string id, DateTimeOffset startedAt)
    {
        var json = JsonSerializer.Serialize(Job(id, startedAt, JobType.Incremental, JobStatus.Ok, Row(Entity, 77777, 77777)), JsonDefaults.Options);
        File.WriteAllText(Path.Combine(_dataDir, "jobs", id + ".json"), json[..(json.Length / 2)]);
    }

    // ---- Referencia: AnalyticsService.GetTableGrowth tal como estaba antes del arreglo (b31ec56) ----

    private static TableGrowthReport ReferenceTableGrowth(IJobService jobs, string pipelineId, string entity, int days, TimeZoneInfo? zone)
    {
        var windowDays = Math.Max(1, days);
        var cutoff = DateTimeOffset.UtcNow.AddDays(-windowDays);

        var jobsInWindow = jobs.ListIndex(pipelineId)
            .Where(e => e.StartedAt >= cutoff)
            .Select(e => jobs.Get(e.Id))
            .OfType<Job>()
            .OrderBy(j => j.StartedAt)
            .ToList();

        var perJobEntity = jobsInWindow
            .Select(j => (Job: j, Entry: j.Entities.FirstOrDefault(e =>
                string.Equals(e.Entity, entity, StringComparison.OrdinalIgnoreCase))))
            .Where(x => x.Entry is not null)
            .ToList();

        var growthByDay = new Dictionary<DateOnly, long>();
        foreach (var (job, entry) in perJobEntity)
        {
            if (entry!.SqlRows is { } rows)
            {
                growthByDay[Day(job.StartedAt, zone)] = rows;
            }
        }

        var growth = growthByDay
            .OrderBy(kv => kv.Key)
            .Select(kv => new TableGrowthPoint(kv.Key, kv.Value))
            .ToList();

        var loadByDay = perJobEntity
            .GroupBy(x => Day(x.Job.StartedAt, zone))
            .ToDictionary(g => g.Key, g => g.Sum(x => (long)x.Entry!.CsvRows));

        var dailyLoad = loadByDay
            .OrderBy(kv => kv.Key)
            .Select(kv => new TableLoadPoint(kv.Key, kv.Value))
            .ToList();

        var topSpikes = loadByDay
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key)
            .Take(5)
            .Select(kv => new TableSpikeDay(kv.Key, kv.Value))
            .ToList();

        return new TableGrowthReport
        {
            PipelineId = pipelineId,
            Entity = entity,
            Days = windowDays,
            Growth = growth,
            DailyLoad = dailyLoad,
            TopSpikeDays = topSpikes,
            CurrentRowCount = growth.Count > 0 ? growth[^1].RowCount : 0,
            TotalRowsLoadedInWindow = loadByDay.Values.Sum(),
        };
    }

    private static DateOnly Day(DateTimeOffset at, TimeZoneInfo? zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Utc).DateTime);
}
