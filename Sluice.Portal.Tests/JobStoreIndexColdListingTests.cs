using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// R2: el primer ListIndex tras arrancar (índice vacío) lee cada job.json entero, y lo hacía bajo el
// lock del índice, que también toman Save y Delete: con decenas de miles de jobs, toda escritura de
// jobs del proceso esperaba segundos al listado. La lectura sigue siendo completa (valida el fichero). El punto de sincronización de estos tests es el aviso
// de un job.json corrupto: el logger de test se queda parado ahí, con el listado a medias.
public sealed class JobStoreIndexColdListingTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-jobindex-cold-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;

    public JobStoreIndexColdListingTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
    }

    private string JobsDir => Path.Combine(_dataDir, "jobs");

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_save_does_not_wait_for_a_cold_listing_in_progress()
    {
        new JobStore(_options).Save(Job("job-a", JobStatus.Ok, minutesAgo: 2));
        File.WriteAllText(Path.Combine(JobsDir, "job-m-broken.json"), "{ no es json");
        using var logger = new BlockingLogger();
        var store = new JobStore(_options, logger);

        var listing = Task.Run(store.ListIndex);
        Assert.True(logger.Entered.Wait(TimeSpan.FromSeconds(10)), "El listado no llegó al job corrupto.");
        try
        {
            var save = Task.Run(() => store.Save(Job("job-z", JobStatus.Running, minutesAgo: 1)));
            Assert.True(await Task.WhenAny(save, Task.Delay(TimeSpan.FromSeconds(5))) == save, "El Save esperó al listado en frío.");
        }
        finally
        {
            logger.Release.Set();
        }

        Assert.Contains("job-a", (await listing).Select(e => e.Id));
        Assert.Equal(["job-z", "job-a"], store.ListIndex().Select(e => e.Id));
    }

    // La carrera que cubre Forget: un Save que cae entre que el listado lee el fichero y vuelca lo
    // leído en el índice no puede dejar como vigente la entrada vieja, aunque el fichero conserve la
    // fecha y el tamaño (dos escrituras en el mismo instante). Un job se lee antes del corrupto y el
    // otro después, así que se cubren las dos ventanas sin depender de cuál es cuál.
    [Fact]
    public async Task A_save_during_a_cold_listing_is_seen_by_the_next_listing_even_with_the_same_date_and_size()
    {
        var writeTime = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        var started = new DateTimeOffset(writeTime);
        var seed = new JobStore(_options);
        foreach (var id in new[] { "job-a", "job-z" })
        {
            seed.Save(Job(id, JobStatus.Running, minutesAgo: 1) with { StartedAt = started });
            File.SetLastWriteTimeUtc(Path.Combine(JobsDir, $"{id}.json"), writeTime);
        }

        var lengths = new[] { "job-a", "job-z" }.Select(id => new FileInfo(Path.Combine(JobsDir, $"{id}.json")).Length).ToList();
        File.WriteAllText(Path.Combine(JobsDir, "job-m-broken.json"), "{ no es json");
        using var logger = new BlockingLogger();
        var store = new JobStore(_options, logger);

        var listing = Task.Run(store.ListIndex);
        Assert.True(logger.Entered.Wait(TimeSpan.FromSeconds(10)), "El listado no llegó al job corrupto.");
        // "running" y "partial" miden lo mismo: el fichero guardado conserva el tamaño.
        var saves = Task.Run(() =>
        {
            foreach (var id in new[] { "job-a", "job-z" })
            {
                store.Save(Job(id, JobStatus.Partial, minutesAgo: 1) with { StartedAt = started });
                File.SetLastWriteTimeUtc(Path.Combine(JobsDir, $"{id}.json"), writeTime);
            }
        });
        await Task.WhenAny(saves, Task.Delay(TimeSpan.FromSeconds(5)));
        logger.Release.Set();
        await listing;
        await saves;

        Assert.Equal(lengths, new[] { "job-a", "job-z" }.Select(id => new FileInfo(Path.Combine(JobsDir, $"{id}.json")).Length));
        Assert.All(store.ListIndex(), e => Assert.Equal(JobStatus.Partial, e.Status));
    }

    // Leer solo los campos del índice no cambia lo que devuelve: las mismas entradas y en el mismo orden
    // que proyectar los jobs completos, con eventos y tablas.
    [Fact]
    public void The_index_matches_the_full_jobs_with_events_and_tables()
    {
        var store = new JobStore(_options);
        var started = new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.FromHours(2));
        for (var i = 0; i < 5; i++)
        {
            store.Save(Job($"job-{i}", (JobStatus)(i % 6), minutesAgo: 0) with
            {
                PipelineId = $"pipe-{i % 2}",
                Type = i % 2 == 0 ? JobType.Incremental : JobType.Force,
                StartedAt = started.AddMinutes(i * 7 % 5),
                FinishedAt = i == 0 ? null : started.AddHours(1),
                Entities = [new JobEntityResult { Entity = "account", CsvRows = i, SqlRows = i * 10, Status = "ok" }],
                Events = [new JobEvent { Level = EventLevel.Info, Message = $"evento {i}" }],
            });
        }

        var expected = new JobStore(_options).ListAll()
            .Select(j => new JobIndexEntry(j.Id, j.PipelineId, j.Type, j.Status, j.StartedAt, j.FinishedAt));

        Assert.Equal(expected, new JobStore(_options).ListIndex());
    }

    // Lo que no es un job no entra en el índice: corrupto, vacío, literal null o sin los campos
    // obligatorios (Id y PipelineId lo son en Job).
    [Fact]
    public void Files_that_are_not_jobs_stay_out_of_the_index()
    {
        var store = new JobStore(_options);
        store.Save(Job("job-ok", JobStatus.Ok, minutesAgo: 1));
        File.WriteAllText(Path.Combine(JobsDir, "job-broken.json"), "{ no es json");
        File.WriteAllText(Path.Combine(JobsDir, "job-empty.json"), "");
        File.WriteAllText(Path.Combine(JobsDir, "job-null.json"), "null");
        File.WriteAllText(Path.Combine(JobsDir, "job-noid.json"), "{}");

        Assert.Equal(["job-ok"], new JobStore(_options).ListIndex().Select(e => e.Id));
    }

    // JSON válido que no se lee como Job (aquí, un evento con un nivel que esta versión no conoce, como
    // el que escribiría un nodo más nuevo): no entra en el índice, se avisa, y los listados de jobs
    // completos no lanzan. Leer solo los campos del índice lo colaba y List/ListRunning reventaban.
    [Fact]
    public void A_job_that_does_not_read_as_a_job_stays_out_of_the_listings()
    {
        new JobStore(_options).Save(Job("job-ok", JobStatus.Running, minutesAgo: 1));
        File.WriteAllText(Path.Combine(JobsDir, "job-future.json"),
            """{"id":"job-future","pipelineId":"pipe-1","status":"running","startedAt":"2026-10-01T00:00:00+00:00","events":[{"level":"nuevo","message":"m"}]}""");
        using var logger = new BlockingLogger();
        logger.Release.Set();
        var jobs = new JobService(new JobStore(_options, logger));

        Assert.Equal(["job-ok"], jobs.ListIndex(null, null, null).Select(e => e.Id));
        Assert.True(logger.Entered.IsSet, "No se avisó del job ilegible.");
        Assert.Equal(["job-ok"], jobs.ListRunning().Select(j => j.Id));
        Assert.Equal(["job-ok"], jobs.List().Select(j => j.Id));
        Assert.Equal(1, jobs.Count());
    }

    // Un job.json que otro proceso tiene abierto: en frío no aparece (no se pudo leer) y, ya en el
    // índice, se queda la última entrada leída hasta que se pueda releer.
    [Fact]
    public void An_unreadable_job_keeps_its_last_entry()
    {
        var store = new JobStore(_options);
        var other = new JobStore(_options);
        other.Save(Job("job-ok", JobStatus.Ok, minutesAgo: 2));
        other.Save(Job("job-busy", JobStatus.Running, minutesAgo: 1));
        var path = Path.Combine(JobsDir, "job-busy.json");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(["job-ok"], new JobStore(_options).ListIndex().Select(e => e.Id));
        }

        Assert.Equal(JobStatus.Running, store.ListIndex().Single(e => e.Id == "job-busy").Status);
        other.Save(Job("job-busy", JobStatus.Error, minutesAgo: 1) with { FinishedAt = DateTimeOffset.UtcNow });
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Equal(JobStatus.Running, store.ListIndex().Single(e => e.Id == "job-busy").Status);
        }

        Assert.Equal(JobStatus.Error, store.ListIndex().Single(e => e.Id == "job-busy").Status);
    }

    private static Job Job(string id, JobStatus status, int minutesAgo) => new()
    {
        Id = id,
        PipelineId = "pipe-1",
        Status = status,
        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    // Se para en el primer aviso (el del job corrupto) hasta que el test lo suelta.
    private sealed class BlockingLogger : ILogger<JobStore>, IDisposable
    {
        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(30));
        }

        public void Dispose()
        {
            Entered.Dispose();
            Release.Dispose();
        }
    }
}
