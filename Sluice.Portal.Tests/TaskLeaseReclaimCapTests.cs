using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// F1: un ingest que tumba el proceso (memoria) dejaba su tarea en claimed/; al vencer el lease el
// reclaim la devolvía a pending, otro worker volvía a caer, y así sin tope: el job seguía "en curso"
// días sin avisar. Ahora la tarea cuenta sus reclamaciones por lease vencido y a la tercera queda en
// error/; el vigilante del scheduler cierra su job en Error para poder reintentarlo.
public sealed class TaskLeaseReclaimCapTests : IDisposable
{
    private const string PipelineId = "pipe-1";
    private const string JobId = "job-cap";
    private const string TaskId = "task-job-cap-ingest";
    private const int LeaseSeconds = 30;

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-reclaim-cap-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly SettingsStore _settings;
    private readonly FixedTimeProvider _time = new();
    private readonly TaskStore _tasks;
    private readonly JobService _jobs;
    private readonly OrphanedJobWatchdog _watchdog;

    public TaskLeaseReclaimCapTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, WorkerId = "w1" });
        _settings = new SettingsStore(_options);
        _settings.Save(new AppSettings { TaskLeaseSeconds = LeaseSeconds });
        _tasks = new TaskStore(_options, _settings, _time);
        _jobs = new JobService(new JobStore(_options));
        _watchdog = new OrphanedJobWatchdog(_jobs, _tasks);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Expired_lease_returns_to_pending_twice_and_the_third_time_the_task_fails()
    {
        await _tasks.EnqueueAsync(NewTask());

        Assert.Equal(1, (await ClaimAndExpireAsync())!.LeaseReclaims);
        Assert.Equal(PipelineTaskStatus.Pending, (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!.Status);

        Assert.Equal(2, (await ClaimAndExpireAsync())!.LeaseReclaims);
        Assert.Equal(PipelineTaskStatus.Pending, (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!.Status);

        await ClaimAndExpireAsync();

        Assert.Equal(0, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
        Assert.Equal(0, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
        var failed = (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!;
        Assert.Equal(PipelineTaskStatus.Error, failed.Status);
        Assert.Equal(TaskStore.MaxLeaseReclaims, failed.LeaseReclaims);
        Assert.NotNull(failed.FinishedAt);
        Assert.Null(failed.ClaimedBy);
        Assert.Contains("3", failed.ErrorMessage);
        Assert.Null(await _tasks.TryClaimAsync(PipelineStage.Ingest, "w9"));
    }

    // Ficheros de tarea escritos antes de existir el contador: se leen con 0 y cuentan desde ahí.
    [Fact]
    public async Task Task_file_without_the_counter_reads_as_zero()
    {
        var path = Path.Combine(_dataDir, "tasks", "ingest", "pending", TaskId + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            $$"""{"id":"{{TaskId}}","stage":"ingest","pipelineId":"{{PipelineId}}","jobId":"{{JobId}}","status":"pending","payload":{},"createdAt":"2026-06-01T10:00:00+00:00"}""");

        Assert.Equal(0, (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!.LeaseReclaims);
        Assert.Equal(1, (await ClaimAndExpireAsync())!.LeaseReclaims);
    }

    // No hay liberación ordenada al apagar: la tarea de un worker que se apaga (o se redespliega) a
    // mitad de etapa se queda en claimed/ y vuelve por el reclaim al vencer su lease, así que cuenta.
    [Fact]
    public async Task Worker_shut_down_mid_stage_counts_as_a_reclaim_when_its_lease_expires()
    {
        CreateJob(JobStatus.Running);
        await _tasks.EnqueueAsync(NewTask());
        using var shutdown = new CancellationTokenSource();
        var ingest = new StageExecutor
        {
            RunAsync = async ct =>
            {
                shutdown.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
            },
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Host(ingest).ProcessStageAsync(PipelineStage.Ingest, "w1", shutdown.Token).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));

        _time.Advance(TimeSpan.FromSeconds(LeaseSeconds + 1));
        await _tasks.ReclaimExpiredLeasesAsync();

        var reclaimed = (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!;
        Assert.Equal((PipelineTaskStatus.Pending, 1), (reclaimed.Status, reclaimed.LeaseReclaims));
    }

    // La cancelación del job sí libera la tarea de forma ordenada (CompleteAsync), sin pasar por el
    // reclaim: no cuenta.
    [Fact]
    public async Task Job_cancelled_mid_stage_releases_the_task_without_counting()
    {
        CreateJob(JobStatus.Running);
        await _tasks.EnqueueAsync(NewTask());
        var ingest = new StageExecutor
        {
            RunAsync = async ct =>
            {
                var job = _jobs.Get(JobId)!;
                _jobs.Update(JobId, job with { Status = JobStatus.Cancelled, FinishedAt = DateTimeOffset.UtcNow });
                await Task.Delay(Timeout.Infinite, ct);
            },
        };

        await Host(ingest).ProcessStageAsync(PipelineStage.Ingest, "w1", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        _time.Advance(TimeSpan.FromSeconds(LeaseSeconds + 1));
        await _tasks.ReclaimExpiredLeasesAsync();

        var released = (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!;
        Assert.Equal((PipelineTaskStatus.Done, 0), (released.Status, released.LeaseReclaims));
    }

    [Fact]
    public async Task Watchdog_closes_the_job_of_a_capped_task_as_error_once_without_waiting_for_the_grace()
    {
        // Recién arrancado: el vigilante de huérfanos (15 min de gracia) no lo tocaría.
        CreateJob(JobStatus.Running);
        await CapTaskAsync();

        var marked = await _watchdog.SweepReclaimCappedAsync(DateTimeOffset.UtcNow);

        var capped = Assert.Single(marked);
        Assert.Equal((JobId, PipelineStage.Ingest), (capped.Job.Id, capped.Stage));
        var job = _jobs.Get(JobId)!;
        Assert.Equal(JobStatus.Error, job.Status);
        Assert.NotNull(job.FinishedAt);
        Assert.Equal("error", job.StageStatus["ingest"]);
        var error = Assert.Single(job.Events, e => e.Level == EventLevel.Error);
        Assert.Equal("Event.Job.LeaseReclaimCap", error.MessageKey);
        Assert.Contains("3", error.Message);
        Assert.Contains("Reintentar", error.Message);

        Assert.Empty(await _watchdog.SweepReclaimCappedAsync(DateTimeOffset.UtcNow));
        Assert.Single(_jobs.Get(JobId)!.Events, e => e.Level == EventLevel.Error);
    }

    // Terminado o cancelado mientras su tarea se agotaba: no se pisa.
    [Theory]
    [InlineData(JobStatus.Cancelled)]
    [InlineData(JobStatus.Ok)]
    public async Task Watchdog_does_not_overwrite_a_finished_or_cancelled_job(JobStatus status)
    {
        CreateJob(status, finishedAt: DateTimeOffset.UtcNow);
        await CapTaskAsync();

        Assert.Empty(await _watchdog.SweepReclaimCappedAsync(DateTimeOffset.UtcNow));
        var job = _jobs.Get(JobId)!;
        Assert.Equal(status, job.Status);
        Assert.Empty(job.Events);
    }

    // Reintentar crea un job nuevo y su tarea (id task-{jobId}-{stage}) nace con el contador a 0; la
    // agotada se queda en error/ como evidencia.
    [Fact]
    public async Task Retry_of_a_job_closed_by_the_cap_enqueues_a_task_with_the_counter_at_zero()
    {
        CreateJob(JobStatus.Running);
        await CapTaskAsync();
        await _watchdog.SweepReclaimCappedAsync(DateTimeOffset.UtcNow);
        var orchestration = new OrchestrationService(
            _options,
            new SinglePipelineService(PipelineId),
            _jobs,
            _tasks,
            new WorkerRegistry(_options),
            new IngestManifestStore(_options),
            new ReportStore(_options),
            new StubParquetArtifactService(),
            new RecordingAuditLog());

        var retry = await orchestration.RetryJobAsync(AuditActor.Ui(), JobId);

        var task = (await _tasks.GetAsync($"task-{retry.Id}-ingest", PipelineStage.Ingest))!;
        Assert.Equal((PipelineTaskStatus.Pending, 0), (task.Status, task.LeaseReclaims));
        Assert.Equal(1, (await ClaimAndExpireAsync())!.LeaseReclaims);
        Assert.Equal(TaskStore.MaxLeaseReclaims, (await _tasks.GetAsync(TaskId, PipelineStage.Ingest))!.LeaseReclaims);
    }

    private async Task CapTaskAsync()
    {
        await _tasks.EnqueueAsync(NewTask());
        for (var i = 0; i < TaskStore.MaxLeaseReclaims; i++)
        {
            await ClaimAndExpireAsync();
        }
    }

    // Reclama la única pendiente, deja vencer su lease (worker caído) y la recupera; devuelve cómo
    // queda la tarea reclamada.
    private async Task<PipelineTask?> ClaimAndExpireAsync()
    {
        var claimed = await _tasks.TryClaimAsync(PipelineStage.Ingest, "w1");
        Assert.NotNull(claimed);
        _time.Advance(TimeSpan.FromSeconds(LeaseSeconds + 1));
        await _tasks.ReclaimExpiredLeasesAsync();
        return await _tasks.GetAsync(claimed!.Id, PipelineStage.Ingest);
    }

    private void CreateJob(JobStatus status, DateTimeOffset? finishedAt = null) =>
        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = status,
            FinishedAt = finishedAt,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

    private static PipelineTask NewTask() =>
        new() { Id = TaskId, Stage = PipelineStage.Ingest, PipelineId = PipelineId, JobId = JobId };

    private WorkerHostService Host(StageExecutor ingest)
    {
        var idle = new StageExecutor();
        return new WorkerHostService(
            _options,
            _tasks,
            new NoRouter(),
            ingest,
            idle,
            idle,
            new WorkerRegistry(_options),
            _jobs,
            _settings,
            new PipelineStore(_options),
            new AlertService(_options, _settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            NullLogger<WorkerHostService>.Instance,
            new RecordingActivityLog())
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(20),
        };
    }

    private sealed class StageExecutor : IIngestExecutor, ISqlExecutor, IReconcileExecutor
    {
        public Func<CancellationToken, Task>? RunAsync { get; set; }

        public Task ExecuteAsync(PipelineTask task, CancellationToken cancellationToken = default) =>
            RunAsync?.Invoke(cancellationToken) ?? Task.CompletedTask;
    }

    private sealed class NoRouter : IStageRouter
    {
        public Task RouteCompletedTaskAsync(PipelineTask task, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class SinglePipelineService(string id) : IPipelineService
    {
        public IReadOnlyList<PipelineModel> List() => throw new NotSupportedException();

        public PipelineModel? Get(string pipelineId) => pipelineId == id
            ? new PipelineModel { Id = id, Name = id, SourceId = "src-1", DestinationId = "dst-1" }
            : null;

        public PipelineModel Create(AuditActor actor, PipelineModel pipeline) => throw new NotSupportedException();
        public Task<PipelineModel?> UpdateAsync(AuditActor actor, string pipelineId, PipelineModel pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineModel? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string pipelineId, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }
}
