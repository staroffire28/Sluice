using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

public class TaskStoreTests : IDisposable
{
    private readonly string _dataDir;
    private readonly FixedTimeProvider _time = new();

    public TaskStoreTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-portal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private TaskStore CreateStore(int leaseSeconds = 120)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var settings = new SettingsStore(options);
        // El lease de tareas ahora vive en SettingsStore (no en env): se persiste para el test.
        settings.Save(new AppSettings { TaskLeaseSeconds = leaseSeconds });
        return new TaskStore(options, settings, _time);
    }

    private static PipelineTask CreateTask(string id, PipelineStage stage = PipelineStage.Ingest) =>
        new()
        {
            Id = id,
            Stage = stage,
            PipelineId = "pipe-1",
            JobId = "job-1",
        };

    [Fact]
    public async Task EnqueueAsync_writes_pending_task_file()
    {
        var store = CreateStore();
        await store.EnqueueAsync(CreateTask("task-1"));

        var path = Path.Combine(_dataDir, "tasks", "ingest", "pending", "task-1.json");
        Assert.True(File.Exists(path));
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
    }

    [Fact]
    public async Task TryClaimAsync_claims_pending_task_atomically()
    {
        var store = CreateStore();
        await store.EnqueueAsync(CreateTask("task-claim"));

        var claimed = await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        Assert.NotNull(claimed);
        Assert.Equal("task-claim", claimed!.Id);
        Assert.Equal(PipelineTaskStatus.Claimed, claimed.Status);
        Assert.Equal("worker-a", claimed.ClaimedBy);
        Assert.NotNull(claimed.LeaseExpiresAt);

        Assert.False(File.Exists(Path.Combine(_dataDir, "tasks", "ingest", "pending", "task-claim.json")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "tasks", "ingest", "claimed", "task-claim.json")));
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
    }

    [Fact]
    public async Task TryClaimAsync_returns_null_when_second_worker_claims_same_task()
    {
        var store = CreateStore();
        await store.EnqueueAsync(CreateTask("task-single"));

        var first = await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");
        var second = await store.TryClaimAsync(PipelineStage.Ingest, "worker-b");

        Assert.NotNull(first);
        Assert.Null(second);
    }

    // Refuerzo del caso anterior bajo concurrencia REAL (réplicas del mismo stage,
    // T6): N workers compitiendo en paralelo por M tareas. El claim por File.Move
    // atómico debe entregar cada tarea a exactamente un worker, sin duplicados ni
    // pérdidas. El bucle se guía por el conteo global de pendientes para no parar
    // antes de tiempo por un null transitorio.
    [Fact]
    public async Task Concurrent_workers_each_task_claimed_exactly_once()
    {
        var store = CreateStore();
        const int taskCount = 60;
        const int workerCount = 8;

        for (var i = 0; i < taskCount; i++)
        {
            await store.EnqueueAsync(CreateTask($"t-{i}"));
        }

        var claims = new ConcurrentBag<string>();

        async Task Worker(string workerId)
        {
            while (store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending) > 0)
            {
                var task = await store.TryClaimAsync(PipelineStage.Ingest, workerId);
                if (task is not null)
                {
                    claims.Add(task.Id);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, workerCount).Select(i => Worker($"worker-{i}")));

        Assert.Equal(taskCount, claims.Count);                 // ninguna perdida
        Assert.Equal(taskCount, claims.Distinct().Count());    // ninguna duplicada
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
    }

    [Fact]
    public async Task ReclaimExpiredLeasesAsync_moves_expired_task_back_to_pending()
    {
        var store = CreateStore(leaseSeconds: 30);
        await store.EnqueueAsync(CreateTask("task-expire"));
        var claimed = await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");
        Assert.NotNull(claimed);

        _time.Advance(TimeSpan.FromSeconds(31));
        await store.ReclaimExpiredLeasesAsync();

        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));

        var reclaimed = await store.TryClaimAsync(PipelineStage.Ingest, "worker-b");
        Assert.NotNull(reclaimed);
        Assert.Equal("worker-b", reclaimed!.ClaimedBy);
    }

    // Leases vencidos bajo concurrencia REAL: cada TryClaimAsync recupera primero los
    // vencidos, así que N workers compiten por devolver la misma tarea a pending y por
    // volver a reclamarla. Cada tarea debe acabar reclamada exactamente una vez, sin
    // excepciones ni copias sobrantes en pending.
    [Fact]
    public async Task Concurrent_workers_reclaim_expired_leases_exactly_once()
    {
        var store = CreateStore(leaseSeconds: 30);
        const int taskCount = 60;
        const int workerCount = 8;

        for (var i = 0; i < taskCount; i++)
        {
            await store.EnqueueAsync(CreateTask($"t-{i}"));
            Assert.NotNull(await store.TryClaimAsync(PipelineStage.Ingest, "worker-crashed"));
        }

        _time.Advance(TimeSpan.FromSeconds(31));

        var claims = new ConcurrentBag<string>();
        var deadline = DateTime.UtcNow.AddSeconds(30);

        async Task Worker(string workerId)
        {
            while (claims.Count < taskCount && DateTime.UtcNow < deadline)
            {
                var task = await store.TryClaimAsync(PipelineStage.Ingest, workerId);
                if (task is not null)
                {
                    claims.Add(task.Id);
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, workerCount).Select(i => Task.Run(() => Worker($"worker-{i}"))));

        Assert.Equal(taskCount, claims.Count);                 // ninguna perdida
        Assert.Equal(taskCount, claims.Distinct().Count());    // ninguna duplicada
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
        Assert.Equal(taskCount, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));

        for (var i = 0; i < taskCount; i++)
        {
            var stored = await store.GetAsync($"t-{i}", PipelineStage.Ingest);
            Assert.NotEqual("worker-crashed", stored!.ClaimedBy);   // ningún claim vencido filtrado
        }
    }

    [Fact]
    public async Task HeartbeatAsync_extends_lease_for_claiming_worker()
    {
        var store = CreateStore(leaseSeconds: 30);
        await store.EnqueueAsync(CreateTask("task-hb"));
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        _time.Advance(TimeSpan.FromSeconds(20));
        var updated = await store.HeartbeatAsync("task-hb", PipelineStage.Ingest, "worker-a");
        Assert.NotNull(updated);

        _time.Advance(TimeSpan.FromSeconds(20));
        await store.ReclaimExpiredLeasesAsync();

        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
    }

    [Fact]
    public async Task CompleteAsync_moves_task_to_done()
    {
        var store = CreateStore();
        await store.EnqueueAsync(CreateTask("task-done"));
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        var done = await store.CompleteAsync("task-done", PipelineStage.Ingest, "worker-a");

        Assert.NotNull(done);
        Assert.Equal(PipelineTaskStatus.Done, done!.Status);
        Assert.NotNull(done.FinishedAt);
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done));
    }

    // Cancelar solo purga lo que aún no ha empezado: la etapa reclamada sigue siendo de su worker,
    // que la detiene en su próximo latido y la libera. Borrarla dejaba el pipeline "libre" mientras
    // ese stage seguía escribiendo parquet y estado.
    [Fact]
    public async Task CancelJobTasksAsync_removes_the_pending_tasks_of_that_job_and_leaves_the_claimed_one()
    {
        var store = CreateStore();
        await store.EnqueueAsync(new PipelineTask { Id = "t-a", Stage = PipelineStage.Ingest, PipelineId = "pipe-1", JobId = "job-1" });
        await store.EnqueueAsync(new PipelineTask { Id = "t-b", Stage = PipelineStage.Sql, PipelineId = "pipe-1", JobId = "job-1" });
        await store.EnqueueAsync(new PipelineTask { Id = "t-other", Stage = PipelineStage.Ingest, PipelineId = "pipe-1", JobId = "job-2" });

        // Claim deja t-a (ordinal primero en ingest) en estado Claimed.
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        var removed = await store.CancelJobTasksAsync("job-1");

        Assert.Equal(1, removed);                                                                  // t-b (pending)
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));    // t-a sigue con su worker
        Assert.Equal(0, store.CountByStatus(PipelineStage.Sql, PipelineTaskStatus.Pending));
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Pending));    // job-2 intacto
    }

    // Un stage reclamado con lease vigente: su worker aún lo ejecuta (también el de un job ya
    // cancelado). Con el lease vencido el worker se da por caído y no bloquea el pipeline.
    [Fact]
    public async Task FindLiveClaimAsync_finds_a_claimed_task_of_the_pipeline_until_its_lease_expires()
    {
        var store = CreateStore(leaseSeconds: 60);
        await store.EnqueueAsync(new PipelineTask { Id = "t-a", Stage = PipelineStage.Ingest, PipelineId = "pipe-1", JobId = "job-1" });
        await store.EnqueueAsync(new PipelineTask { Id = "t-b", Stage = PipelineStage.Sql, PipelineId = "pipe-2", JobId = "job-2" });
        Assert.Null(await store.FindLiveClaimAsync("pipe-1"));

        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        Assert.Equal("job-1", (await store.FindLiveClaimAsync("pipe-1"))?.JobId);
        Assert.Null(await store.FindLiveClaimAsync("pipe-2"));
        _time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(await store.FindLiveClaimAsync("pipe-1"));
    }

    // Un JSON corrupto en claimed/ hacía lanzar al reclaim (todas las etapas dejaban de reclamar) y a
    // FindLiveClaimAsync, es decir, a la guarda de Run, Reset y Restore de cualquier pipeline. La tarea
    // ilegible se aparta a error/ y el resto sigue.
    [Fact]
    public async Task An_unreadable_claimed_task_is_quarantined_instead_of_blocking_every_pipeline()
    {
        var store = CreateStore();
        var claimedDir = Path.Combine(_dataDir, "tasks", "ingest", "claimed");
        await File.WriteAllTextAsync(Path.Combine(claimedDir, "task-bad.json"), "{ not json");

        Assert.Null(await store.FindLiveClaimAsync("pipe-1"));
        await store.ReclaimExpiredLeasesAsync();

        Assert.False(File.Exists(Path.Combine(claimedDir, "task-bad.json")));
        Assert.Single(Directory.GetFiles(Path.Combine(_dataDir, "tasks", "ingest", "error"), "task-bad*.json"));
        Assert.Null(await store.GetAsync("task-bad", PipelineStage.Ingest));
    }

    [Fact]
    public async Task An_unreadable_pending_task_is_quarantined_and_the_next_one_is_claimed()
    {
        var store = CreateStore();
        await File.WriteAllTextAsync(Path.Combine(_dataDir, "tasks", "ingest", "pending", "task-0bad.json"), "{ not json");
        await store.EnqueueAsync(CreateTask("task-1"));

        var claimed = await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        Assert.Equal("task-1", claimed?.Id);
        Assert.Single(Directory.GetFiles(Path.Combine(_dataDir, "tasks", "ingest", "error"), "task-0bad*.json"));
    }

    [Fact]
    public async Task FailAsync_moves_task_to_error()
    {
        var store = CreateStore();
        await store.EnqueueAsync(CreateTask("task-fail"));
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");

        var failed = await store.FailAsync("task-fail", PipelineStage.Ingest, "worker-a", "boom");

        Assert.NotNull(failed);
        Assert.Equal(PipelineTaskStatus.Error, failed!.Status);
        Assert.Equal("boom", failed.ErrorMessage);
    }
}