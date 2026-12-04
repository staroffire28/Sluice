using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// I7: una tarea que quedó en claimed/ sin lease (el claim cayó entre mover el fichero y escribir el
// lease) se recupera cuando pasa el lease; completar o fallar una tarea toma su lock; el índice de
// jobs no pierde un job por un error de IO transitorio; y el latido sigue el lease vigente.
public sealed class TaskLeaseOrphanTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-lease-orphan-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;

    public TaskLeaseOrphanTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_claimed_task_without_lease_older_than_the_lease_goes_back_to_pending()
    {
        var store = Store(leaseSeconds: 120);
        var orphan = WriteClaimedWithoutLease("task-orphan", age: TimeSpan.FromSeconds(200));
        var fresh = WriteClaimedWithoutLease("task-fresh", age: TimeSpan.Zero);

        await store.ReclaimExpiredLeasesAsync();

        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(fresh));
        var claimed = await store.TryClaimAsync(PipelineStage.Ingest, "worker-2");
        Assert.Equal(("task-orphan", "worker-2"), (claimed!.Id, claimed.ClaimedBy));
    }

    // Con el lock de la tarea en manos de otro proceso (un reclaim que la está devolviendo a pending),
    // completar no mueve el fichero: lanza y el llamador lo reintenta.
    [Fact]
    public async Task Completing_a_task_waits_for_its_lock()
    {
        var store = Store(leaseSeconds: 120);
        await store.EnqueueAsync(new PipelineTask { Id = "task-1", Stage = PipelineStage.Ingest, PipelineId = "p", JobId = "j" });
        Assert.NotNull(await store.TryClaimAsync(PipelineStage.Ingest, "worker-1"));

        using (await FileLock.AcquireAsync(Path.Combine(_dataDir, "locks", "task-Ingest-task-1.lock"), TimeSpan.FromSeconds(5)))
        {
            await Assert.ThrowsAsync<TaskBusyException>(() => store.CompleteAsync("task-1", PipelineStage.Ingest, "worker-1"));
            Assert.True(File.Exists(Path.Combine(_dataDir, "tasks", "ingest", "claimed", "task-1.json")));
        }

        Assert.NotNull(await store.CompleteAsync("task-1", PipelineStage.Ingest, "worker-1"));
    }

    // Un job que cambió y no se puede leer en ese momento (otro proceso lo tiene abierto) sigue en el
    // índice con lo último que se leyó: quitarlo hacía que un job en curso pareciera no existir.
    [Fact]
    public void The_job_index_keeps_a_job_it_cannot_read_for_a_moment()
    {
        // El portal indexa lo que escribe un worker (otro proceso, otra instancia sobre el mismo DATA_DIR).
        var store = new JobStore(_options);
        var worker = new JobService(new JobStore(_options));
        worker.Create(new Job { Id = "job-run", PipelineId = "p", Status = JobStatus.Running });
        Assert.Single(store.ListIndex());

        worker.AppendEvent("job-run", EventLevel.Info, "otro evento");
        using (new FileStream(Path.Combine(_dataDir, "jobs", "job-run.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("job-run", Assert.Single(store.ListIndex()).Id);
        }

        Assert.Single(store.ListIndex());
    }

    // Bajar el lease desde Ajustes con una tarea en curso: el latido pasa al intervalo nuevo en el
    // siguiente tick. Con el intervalo fijado al empezar, el lease nuevo vencía antes del siguiente
    // latido y otra réplica ejecutaba la misma tarea.
    [Fact]
    public async Task The_heartbeat_follows_a_lease_lowered_while_it_runs()
    {
        var settings = new SettingsStore(_options);
        settings.Save(new AppSettings { TaskLeaseSeconds = 300 });
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var tasks = new CountingHeartbeats();
        using var cts = new CancellationTokenSource();
        var loop = Host(tasks, settings, time).HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => { }, () => { }, cts.Token);

        settings.Save(new AppSettings { TaskLeaseSeconds = 30 });
        time.Advance(TimeSpan.FromSeconds(100));
        await tasks.WaitForCallsAsync(1);
        time.Advance(TimeSpan.FromSeconds(10));
        await tasks.WaitForCallsAsync(2);

        cts.Cancel();
        await loop;
    }

    private TaskStore Store(int leaseSeconds)
    {
        var settings = new SettingsStore(_options);
        settings.Save(new AppSettings { TaskLeaseSeconds = leaseSeconds });
        return new TaskStore(_options, settings);
    }

    // Lo que deja un claim que cae tras mover el pendiente a claimed/ y antes de escribir el lease.
    private string WriteClaimedWithoutLease(string id, TimeSpan age)
    {
        var path = Path.Combine(_dataDir, "tasks", "ingest", "claimed", $"{id}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicJsonFile.Write(path, new PipelineTask { Id = id, Stage = PipelineStage.Ingest, PipelineId = "p", JobId = "j", Status = PipelineTaskStatus.Pending });
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        return path;
    }

    private WorkerHostService Host(ITaskStore tasks, SettingsStore settings, TimeProvider time) =>
        new(_options, tasks, null!, null!, null!, null!, new WorkerRegistry(_options), new JobService(new JobStore(_options)),
            settings, null!, null!, NullLogger<WorkerHostService>.Instance, null!, time);

    private sealed class CountingHeartbeats : ITaskStore
    {
        private int _calls;

        public async Task WaitForCallsAsync(int expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (Volatile.Read(ref _calls) < expected)
            {
                Assert.True(DateTime.UtcNow < deadline, $"El latido solo llamó {Volatile.Read(ref _calls)} vez/veces.");
                await Task.Delay(10);
            }
        }

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult<PipelineTask?>(new PipelineTask { Id = taskId, Stage = stage, PipelineId = "p", JobId = "j", ClaimedBy = workerId });
        }

        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => 0;
        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
    }
}
