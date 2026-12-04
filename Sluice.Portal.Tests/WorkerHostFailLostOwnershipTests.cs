using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// ProcessStageAsync con el stage fallando y FailAsync devolviendo null (la tarea ya es de otro worker:
// perdió el lease sin que el latido lo detectara). La etapa la está ejecutando otra réplica, así que
// este worker no debe marcar el job como Error ni disparar la alerta.
public sealed class WorkerHostFailLostOwnershipTests : IDisposable
{
    private const string WorkerId = "w1";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-fail-lost-" + Guid.NewGuid().ToString("N"));

    public WorkerHostFailLostOwnershipTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_failure_after_losing_the_task_does_not_mark_the_job_as_failed()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, WorkerId = WorkerId });
        var settings = new SettingsStore(options);
        var jobs = new JobService(new JobStore(options));
        var tasks = new NotOursOnFailTaskStore(new TaskStore(options, settings));
        var host = new WorkerHostService(
            options,
            tasks,
            new NoopRouter(),
            new FailingIngestExecutor(),
            null!,
            null!,
            new WorkerRegistry(options),
            jobs,
            settings,
            new PipelineStore(options),
            new AlertService(options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            NullLogger<WorkerHostService>.Instance,
            new RecordingActivityLog());
        jobs.Create(new Job
        {
            Id = "job-fail-lost",
            PipelineId = "pipe-fail-lost",
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new() { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        await tasks.EnqueueAsync(new PipelineTask { Id = "task-fail-lost", Stage = PipelineStage.Ingest, PipelineId = "pipe-fail-lost", JobId = "job-fail-lost" });

        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, tasks.Fails);
        var job = jobs.Get("job-fail-lost")!;
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal("running", job.StageStatus["ingest"]);
    }

    private sealed class FailingIngestExecutor : IIngestExecutor
    {
        public Task ExecuteAsync(PipelineTask task, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("fallo del stage");
    }

    private sealed class NoopRouter : IStageRouter
    {
        public Task RouteCompletedTaskAsync(PipelineTask completed, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    // TaskStore real salvo FailAsync, que dice "ya no es tuya" (ClaimedBy de otra réplica).
    private sealed class NotOursOnFailTaskStore(TaskStore inner) : ITaskStore
    {
        private int _fails;

        public int Fails => Volatile.Read(ref _fails);

        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _fails);
            return Task.FromResult<PipelineTask?>(null);
        }

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => inner.HeartbeatAsync(taskId, stage, workerId, cancellationToken);
        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => inner.CompleteAsync(taskId, stage, workerId, cancellationToken);
        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) => inner.EnqueueAsync(task, cancellationToken);
        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => inner.TryClaimAsync(stage, workerId, cancellationToken);
        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) => inner.GetAsync(taskId, stage, cancellationToken);
        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) => inner.ReclaimExpiredLeasesAsync(cancellationToken);
        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => inner.CountByStatus(stage, status);
        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) => inner.CancelJobTasksAsync(jobId, cancellationToken);
        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) => inner.FindLiveClaimAsync(pipelineId, cancellationToken);
    }
}
