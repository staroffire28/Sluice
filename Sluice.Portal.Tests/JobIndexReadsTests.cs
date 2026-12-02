using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Analytics;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// R1: la exportación de jobs y el crecimiento de una tabla en Analytics cargaban todos los job.json
// completos (con sus eventos y tablas) en el api. Ahora filtran sobre el índice (JobIndexEntry) y
// solo leen enteros los jobs que de verdad usan.
public sealed class JobIndexReadsTests : IClassFixture<ApiWebApplicationFactory>, IDisposable
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-job-index-reads-" + Guid.NewGuid().ToString("N"));

    public JobIndexReadsTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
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
    public async Task The_jobs_export_reads_only_the_index()
    {
        CountingJobService? counting = null;
        var client = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddSingleton<IJobService>(sp => counting = new CountingJobService(new JobService(sp.GetRequiredService<JobStore>())))))
            .CreateClient();
        var login = await client.PostAsJsonAsync("/auth/login", new { Key = ApiWebApplicationFactory.UiKey });
        login.EnsureSuccessStatusCode();
        counting!.Create(Job("job-idx-a", "pipe-idx", new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero)));
        counting.Create(Job("job-idx-b", "pipe-idx", new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));

        var response = await client.GetAsync("/api/jobs/export?pipelineId=pipe-idx&from=2026-10-09&to=2026-10-09");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var lines = (await response.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.StartsWith("job-idx-b,pipe-idx,", lines[1].TrimStart('﻿'));
        Assert.Equal(0, counting.FullJobsRead);
    }

    // Solo se leen los jobs dentro de la ventana de días, no todos los del pipeline, y de ellos solo
    // la fecha y las filas por tabla: ninguno se lee entero (R1 de rendimiento).
    [Fact]
    public void Table_growth_reads_only_the_table_rows_of_the_jobs_in_its_window()
    {
        var jobs = new CountingJobService(new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }))));
        var now = DateTimeOffset.UtcNow;
        jobs.Create(Job("job-old-1", "pipe-1", now.AddDays(-200)));
        jobs.Create(Job("job-old-2", "pipe-1", now.AddDays(-150)));
        jobs.Create(Job("job-recent", "pipe-1", now.AddDays(-2)));
        jobs.Create(Job("job-other", "pipe-2", now.AddDays(-1)));

        var report = new AnalyticsService(jobs, null!, null!).GetTableGrowth("pipe-1", "account", days: 90);

        Assert.Equal(100, report.CurrentRowCount);
        Assert.Equal(0, jobs.FullJobsRead);
        Assert.Equal(1, jobs.TableRowsRead);
    }

    [Fact]
    public void The_index_listing_filters_like_the_job_listing()
    {
        var jobs = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir })));
        jobs.Create(Job("job-1", "pipe-1", new DateTimeOffset(2026, 10, 7, 12, 0, 0, TimeSpan.Zero)));
        jobs.Create(Job("job-2", "pipe-1", new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero), JobStatus.Error));
        jobs.Create(Job("job-3", "pipe-1", new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));
        jobs.Create(Job("job-4", "pipe-2", new DateTimeOffset(2026, 10, 9, 12, 0, 0, TimeSpan.Zero)));
        var range = new DateRange(new DateOnly(2026, 10, 8), null);

        Assert.Equal(
            jobs.List(1, 100, "pipe-1", null, range).Select(j => j.Id),
            jobs.ListIndex("pipe-1", null, range).Select(e => e.Id));
        Assert.Equal(["job-2"], jobs.ListIndex(null, JobStatus.Error, null).Select(e => e.Id));
    }

    private static Job Job(string id, string pipelineId, DateTimeOffset startedAt, JobStatus status = JobStatus.Ok) => new()
    {
        Id = id,
        PipelineId = pipelineId,
        Status = status,
        StartedAt = startedAt,
        FinishedAt = startedAt.AddMinutes(5),
        Entities = [new JobEntityResult { Entity = "account", CsvRows = 10, SqlRows = 100, Status = "ok" }],
    };

    // Cuenta los jobs leídos enteros (Get y List) y, aparte, las lecturas ligeras de filas por tabla;
    // el índice no cuenta.
    private sealed class CountingJobService(IJobService inner) : IJobService
    {
        private int _fullJobsRead;
        private int _tableRowsRead;

        public int FullJobsRead => _fullJobsRead;

        public int TableRowsRead => _tableRowsRead;

        public JobTableRows? GetTableRows(string id)
        {
            Interlocked.Increment(ref _tableRowsRead);
            return inner.GetTableRows(id);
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
