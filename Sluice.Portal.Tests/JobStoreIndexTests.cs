using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Los listados de jobs filtran sobre un índice en memoria en vez de leer todos los job.json en cada
// consulta (con unos miles de jobs eran segundos por llamada, y el Dashboard hacía dos cada 3 s). El
// riesgo de una caché es quedarse vieja: otro proceso (un worker en distribuido) escribe los mismos
// ficheros, así que se prueba con dos instancias sobre el mismo DATA_DIR.
public sealed class JobStoreIndexTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-jobindex-" + Guid.NewGuid().ToString("N"));
    private readonly JobService _portal;
    private readonly JobService _worker;
    private readonly JobStore _workerStore;

    public JobStoreIndexTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _portal = new JobService(new JobStore(options));
        _workerStore = new JobStore(options);
        _worker = new JobService(_workerStore);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Listings_see_what_another_process_writes_and_deletes()
    {
        _worker.Create(Job("job-a", JobStatus.Running, minutesAgo: 2));
        Assert.Equal(["job-a"], _portal.ListRunning().Select(j => j.Id));

        var job = _worker.Get("job-a")!;
        _worker.Update("job-a", job with { Status = JobStatus.Ok, FinishedAt = DateTimeOffset.UtcNow });
        Assert.Empty(_portal.ListRunning());
        Assert.Equal(JobStatus.Ok, Assert.Single(_portal.List()).Status);
        // El filtro por estado sale solo del índice: con una entrada vieja no lo encontraría.
        Assert.Equal(1, _portal.Count(status: JobStatus.Ok));
        Assert.Equal(0, _portal.Count(status: JobStatus.Running));

        _worker.Create(Job("job-b", JobStatus.Running, minutesAgo: 1));
        Assert.Equal(2, _portal.Count());
        _workerStore.Delete("job-a");
        Assert.Equal(["job-b"], _portal.List().Select(j => j.Id));
    }

    // Lo que devuelven no cambia: jobs completos (con eventos), del más reciente al más antiguo, y
    // List/Count coinciden con los filtros.
    [Fact]
    public void List_returns_full_jobs_ordered_and_paged_like_before()
    {
        _portal.Create(Job("job-old", JobStatus.Ok, minutesAgo: 30, pipelineId: "pipe-1"));
        _portal.Create(Job("job-mid", JobStatus.Error, minutesAgo: 20, pipelineId: "pipe-2"));
        _portal.Create(Job("job-new", JobStatus.Ok, minutesAgo: 10, pipelineId: "pipe-1"));
        _portal.AppendEvent("job-mid", EventLevel.Error, "boom");

        Assert.Equal(["job-new", "job-mid", "job-old"], _portal.List().Select(j => j.Id));
        Assert.Equal(["job-mid"], _portal.List(page: 2, pageSize: 1).Select(j => j.Id));
        Assert.Equal("boom", Assert.Single(_portal.List(status: JobStatus.Error)).Events.Single().Message);
        Assert.Equal(2, _portal.Count(pipelineId: "pipe-1"));
        Assert.Equal(["job-new", "job-old"], _portal.List(pipelineId: "pipe-1").Select(j => j.Id));
    }

    // Un job.json corrupto se omite sin tumbar el listado, como antes.
    [Fact]
    public void A_corrupt_job_file_is_skipped()
    {
        _portal.Create(Job("job-ok", JobStatus.Ok, minutesAgo: 1));
        File.WriteAllText(Path.Combine(_dataDir, "jobs", "job-broken.json"), "{ no es json");

        Assert.Equal(["job-ok"], _portal.List().Select(j => j.Id));
        Assert.Equal(1, _portal.Count());
    }

    private static Job Job(string id, JobStatus status, int minutesAgo, string pipelineId = "pipe-1") => new()
    {
        Id = id,
        PipelineId = pipelineId,
        Status = status,
        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        FinishedAt = status == JobStatus.Running ? null : DateTimeOffset.UtcNow,
    };
}
