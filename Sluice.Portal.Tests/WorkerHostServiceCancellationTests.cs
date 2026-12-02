using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Un stage cortado (lease perdido o apagado) puede terminar con una excepción que no es una OCE:
// el driver de SQL traduce la cancelación a SqlException. No es un fallo del job: la tarea se
// conserva para quien la reclame, sin marcar Error un job que otra réplica sigue ejecutando.
public sealed class WorkerHostServiceCancellationTests : IDisposable
{
    private const string WorkerId = "w1";
    private const string JobId = "job-1";
    private const string TaskId = "task-job-1-sql";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-worker-cancel-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly SettingsStore _settings;
    private readonly JobService _jobs;
    private readonly TaskStore _tasks;
    private readonly StageExecutor _sql = new();
    private readonly WorkerHostService _host;

    public WorkerHostServiceCancellationTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, WorkerId = WorkerId });
        _settings = new SettingsStore(_options);
        _jobs = new JobService(new JobStore(_options));
        _tasks = new TaskStore(_options, _settings);
        var idle = new StageExecutor();
        _host = new WorkerHostService(
            _options,
            _tasks,
            new NoRouter(),
            idle,
            _sql,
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

        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = "pipe-1",
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Otra réplica reclama la tarea tras vencer el lease y el stage termina con una SqlException
    // (aquí, otra excepción cualquiera): antes caía en el catch general y marcaba el job Error.
    [Fact]
    public async Task Lease_lost_with_a_non_cancellation_exception_does_not_fail_the_job()
    {
        await _tasks.EnqueueAsync(NewTask());
        _sql.RunAsync = async ct =>
        {
            // Una hora después el lease de w1 ha vencido: w2 lo recupera y lo reclama.
            var other = new TaskStore(_options, _settings, new FixedTimeProvider(DateTimeOffset.UtcNow.AddHours(1)));
            await other.ReclaimExpiredLeasesAsync();
            Assert.NotNull(await other.TryClaimAsync(PipelineStage.Sql, "w2"));
            await WaitForCancellationThenThrowAsync(ct);
        };

        await _host.ProcessStageAsync(PipelineStage.Sql, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        var claimed = await _tasks.GetAsync(TaskId, PipelineStage.Sql);
        Assert.Equal((PipelineTaskStatus.Claimed, "w2"), (claimed!.Status, claimed.ClaimedBy));
        Assert.Equal(JobStatus.Running, _jobs.Get(JobId)!.Status);
    }

    // Apagado del worker (SIGTERM) durante un MERGE que el driver corta con una SqlException: la
    // tarea sigue en claimed/ para reclamarla al vencer el lease, y el job no se marca fallido.
    [Fact]
    public async Task Shutdown_with_a_non_cancellation_exception_keeps_the_task_claimed()
    {
        await _tasks.EnqueueAsync(NewTask());
        using var shutdown = new CancellationTokenSource();
        _sql.RunAsync = ct =>
        {
            shutdown.Cancel();
            return WaitForCancellationThenThrowAsync(ct);
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _host.ProcessStageAsync(PipelineStage.Sql, WorkerId, shutdown.Token).WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.Equal(1, _tasks.CountByStatus(PipelineStage.Sql, PipelineTaskStatus.Claimed));
        Assert.Equal(0, _tasks.CountByStatus(PipelineStage.Sql, PipelineTaskStatus.Error));
        Assert.Equal(JobStatus.Running, _jobs.Get(JobId)!.Status);
    }

    private static async Task WaitForCancellationThenThrowAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            // Como el driver de SQL: la cancelación sale como otra excepción.
            throw new InvalidOperationException("Operation cancelled by user.");
        }
    }

    private static PipelineTask NewTask() =>
        new() { Id = TaskId, Stage = PipelineStage.Sql, PipelineId = "pipe-1", JobId = JobId };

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
}
