using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// ProcessStageAsync con el latido devolviendo null (la tarea ya es de otro worker): el stage se
// corta y se abandona. Ni FailAsync, ni el job a Error, ni enrutado: la tarea la sigue quien la tiene.
public sealed class WorkerHostLeaseLostTests : IDisposable
{
    private const string WorkerId = "w1";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-lease-lost-" + Guid.NewGuid().ToString("N"));

    public WorkerHostLeaseLostTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_lost_lease_abandons_the_stage_without_failing_the_task_or_the_job_and_without_routing()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, WorkerId = WorkerId });
        var settings = new SettingsStore(options);
        var jobs = new JobService(new JobStore(options));
        var tasks = new LeaseLostTaskStore(new TaskStore(options, settings));
        var ingest = new BlockingIngestExecutor();
        var router = new RecordingRouter();
        var host = new WorkerHostService(
            options,
            tasks,
            router,
            ingest,
            null!,
            null!,
            new WorkerRegistry(options),
            jobs,
            settings,
            new PipelineStore(options),
            new AlertService(options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            NullLogger<WorkerHostService>.Instance,
            new RecordingActivityLog())
        {
            HeartbeatInterval = TimeSpan.FromMilliseconds(10),
        };
        jobs.Create(new Job
        {
            Id = "job-lost",
            PipelineId = "pipe-lost",
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new() { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        await tasks.EnqueueAsync(new PipelineTask { Id = "task-lost", Stage = PipelineStage.Ingest, PipelineId = "pipe-lost", JobId = "job-lost" });

        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(ingest.Cancelled);
        Assert.True(tasks.Heartbeats > 0);
        Assert.Equal(0, tasks.Fails);
        Assert.Equal(0, tasks.Completes);
        Assert.Empty(router.Routed);
        var job = jobs.Get("job-lost")!;
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Equal("running", job.StageStatus["ingest"]);
        Assert.Equal(1, tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
    }

    // Ejecuta el stage hasta que lo cortan.
    private sealed class BlockingIngestExecutor : IIngestExecutor
    {
        public bool Cancelled { get; private set; }

        public async Task ExecuteAsync(PipelineTask task, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }
    }

    private sealed class RecordingRouter : IStageRouter
    {
        public List<PipelineTask> Routed { get; } = [];

        public Task RouteCompletedTaskAsync(PipelineTask completed, CancellationToken cancellationToken = default)
        {
            Routed.Add(completed);
            return Task.CompletedTask;
        }
    }

    // TaskStore real salvo el latido, que dice "ya no es tuya"; cuenta los cierres.
    private sealed class LeaseLostTaskStore(TaskStore inner) : ITaskStore
    {
        private int _heartbeats;
        private int _fails;
        private int _completes;

        public int Heartbeats => Volatile.Read(ref _heartbeats);
        public int Fails => Volatile.Read(ref _fails);
        public int Completes => Volatile.Read(ref _completes);

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _heartbeats);
            return Task.FromResult<PipelineTask?>(null);
        }

        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _fails);
            return inner.FailAsync(taskId, stage, workerId, error, cancellationToken);
        }

        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _completes);
            return inner.CompleteAsync(taskId, stage, workerId, cancellationToken);
        }

        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) => inner.EnqueueAsync(task, cancellationToken);
        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => inner.TryClaimAsync(stage, workerId, cancellationToken);
        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) => inner.GetAsync(taskId, stage, cancellationToken);
        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) => inner.ReclaimExpiredLeasesAsync(cancellationToken);
        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => inner.CountByStatus(stage, status);
        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) => inner.CancelJobTasksAsync(jobId, cancellationToken);
        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) => inner.FindLiveClaimAsync(pipelineId, cancellationToken);
    }
}
