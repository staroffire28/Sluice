using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// F1: un job en curso cuya tarea sigue viva (pending o claimed) no es huérfano, así que nada avisaba
// aunque llevara días sin avanzar. Tras 6 h sin actividad (inicio, último evento o progreso de etapa)
// se le añade un evento Warning, sin cambiar su estado; ese evento cuenta como actividad.
public sealed class StalledJobWatchTests : IDisposable
{
    private const string PipelineId = "pipe-1";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-stalled-" + Guid.NewGuid().ToString("N"));
    private readonly JobService _jobs;
    private readonly TaskStore _tasks;
    private readonly JobProgressStore _progress;
    private readonly OrphanedJobWatchdog _watchdog;

    public StalledJobWatchTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _jobs = new JobService(new JobStore(options));
        _tasks = new TaskStore(options, new SettingsStore(options));
        _progress = new JobProgressStore(new IngestManifestStore(options));
        _watchdog = new OrphanedJobWatchdog(_jobs, _tasks, _progress);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Running_job_with_a_live_task_and_no_activity_for_6_h_gets_one_warning_and_stays_running(bool claimed)
    {
        CreateJob("job-stuck", JobStatus.Running, startedAgo: TimeSpan.FromHours(9), lastEventAgo: TimeSpan.FromHours(7));
        await _tasks.EnqueueAsync(new PipelineTask { Id = "task-job-stuck-ingest", Stage = PipelineStage.Ingest, PipelineId = PipelineId, JobId = "job-stuck" });
        if (claimed)
        {
            Assert.NotNull(await _tasks.TryClaimAsync(PipelineStage.Ingest, "w1"));
        }

        // El vigilante de huérfanos lo ignora: tiene una tarea viva.
        Assert.Empty(await _watchdog.SweepAsync(DateTimeOffset.UtcNow));
        var stalled = Assert.Single(_watchdog.WarnStalled(DateTimeOffset.UtcNow));

        Assert.Equal(("job-stuck", "ingest"), (stalled.Job.Id, stalled.Stage));
        Assert.True(stalled.Idle >= TimeSpan.FromHours(7));
        var job = _jobs.Get("job-stuck")!;
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Null(job.FinishedAt);
        var warning = Assert.Single(job.Events, e => e.Level == EventLevel.Warning);
        Assert.Equal("Event.Job.Stalled", warning.MessageKey);
        Assert.Contains("7 h", warning.Message);
        Assert.Contains("ingest", warning.Message);

        // El aviso cuenta como actividad: un segundo poll inmediato no lo repite.
        Assert.Empty(_watchdog.WarnStalled(DateTimeOffset.UtcNow));
        Assert.Single(_jobs.Get("job-stuck")!.Events, e => e.Level == EventLevel.Warning);
    }

    [Fact]
    public void Running_job_with_recent_activity_is_not_warned()
    {
        CreateJob("job-busy", JobStatus.Running, startedAgo: TimeSpan.FromHours(20), lastEventAgo: TimeSpan.FromHours(5));
        CreateJob("job-fresh", JobStatus.Running, startedAgo: TimeSpan.FromHours(1));

        Assert.Empty(_watchdog.WarnStalled(DateTimeOffset.UtcNow));
        Assert.Empty(_jobs.Get("job-busy")!.Events.Where(e => e.Level == EventLevel.Warning));
    }

    // Un MERGE largo que sí avanza no escribe eventos, pero sí su progress.json.
    [Fact]
    public void Running_job_whose_stage_progress_moved_recently_is_not_warned()
    {
        CreateJob("job-merge", JobStatus.Running, startedAgo: TimeSpan.FromHours(10), lastEventAgo: TimeSpan.FromHours(9));
        _progress.Save(PipelineId, new JobProgress { JobId = "job-merge", Stage = "sql", UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-10) });

        Assert.Empty(_watchdog.WarnStalled(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Finished_jobs_are_not_warned()
    {
        CreateJob("job-done", JobStatus.Ok, startedAgo: TimeSpan.FromHours(30), finished: true);
        CreateJob("job-partial-done", JobStatus.Partial, startedAgo: TimeSpan.FromHours(30), finished: true);

        Assert.Empty(_watchdog.WarnStalled(DateTimeOffset.UtcNow));
        Assert.Empty(_jobs.Get("job-done")!.Events);
    }

    private void CreateJob(string id, JobStatus status, TimeSpan startedAgo, TimeSpan? lastEventAgo = null, bool finished = false) =>
        _jobs.Create(new Job
        {
            Id = id,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = status,
            CurrentStage = PipelineStage.Ingest,
            StartedAt = DateTimeOffset.UtcNow - startedAgo,
            FinishedAt = finished ? DateTimeOffset.UtcNow : null,
            Events = lastEventAgo is { } ago
                ? [new JobEvent { At = DateTimeOffset.UtcNow - ago, Level = EventLevel.Info, Message = "progreso" }]
                : [],
        });
}
