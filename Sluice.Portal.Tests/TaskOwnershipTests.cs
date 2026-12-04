using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Una tarea reclamada solo la puede cerrar o renovar su worker. Otro worker (o el mismo después de
// perder el lease) recibe null y la tarea queda tal cual: ni se mueve de claimed/ ni cambia su lease.
public sealed class TaskOwnershipTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-portal-tests", Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new();

    public TaskOwnershipTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    public enum Operation
    {
        Complete,
        Fail,
        Heartbeat,
    }

    [Theory]
    [InlineData(Operation.Complete)]
    [InlineData(Operation.Fail)]
    [InlineData(Operation.Heartbeat)]
    public async Task Another_worker_gets_null_and_the_task_stays_untouched(Operation operation)
    {
        var store = CreateStore();
        await store.EnqueueAsync(NewTask("task-owned"));
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");
        var before = File.ReadAllBytes(ClaimedPath("task-owned"));
        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.Null(await RunAsync(store, operation, "task-owned", "worker-b"));

        Assert.Equal(before, File.ReadAllBytes(ClaimedPath("task-owned")));
        Assert.Equal(1, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done));
        Assert.Equal(0, store.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Error));
    }

    // Lease perdido: el reclaim la devolvió a pending y la tomó otro worker. El primero, que sigue
    // vivo, ya no puede cerrarla ni renovarla.
    [Theory]
    [InlineData(Operation.Complete)]
    [InlineData(Operation.Fail)]
    [InlineData(Operation.Heartbeat)]
    public async Task The_worker_that_lost_the_lease_gets_null_and_the_new_owner_keeps_it(Operation operation)
    {
        var store = CreateStore(leaseSeconds: 30);
        await store.EnqueueAsync(NewTask("task-lost"));
        await store.TryClaimAsync(PipelineStage.Ingest, "worker-a");
        _time.Advance(TimeSpan.FromSeconds(31));
        await store.ReclaimExpiredLeasesAsync();
        Assert.NotNull(await store.TryClaimAsync(PipelineStage.Ingest, "worker-b"));
        var before = File.ReadAllBytes(ClaimedPath("task-lost"));

        Assert.Null(await RunAsync(store, operation, "task-lost", "worker-a"));

        Assert.Equal(before, File.ReadAllBytes(ClaimedPath("task-lost")));
        Assert.Equal("worker-b", (await store.GetAsync("task-lost", PipelineStage.Ingest))!.ClaimedBy);
        Assert.NotNull(await store.CompleteAsync("task-lost", PipelineStage.Ingest, "worker-b"));
    }

    private static Task<PipelineTask?> RunAsync(TaskStore store, Operation operation, string taskId, string workerId) => operation switch
    {
        Operation.Complete => store.CompleteAsync(taskId, PipelineStage.Ingest, workerId),
        Operation.Fail => store.FailAsync(taskId, PipelineStage.Ingest, workerId, "boom"),
        _ => store.HeartbeatAsync(taskId, PipelineStage.Ingest, workerId),
    };

    private TaskStore CreateStore(int leaseSeconds = 120)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var settings = new SettingsStore(options);
        settings.Save(new AppSettings { TaskLeaseSeconds = leaseSeconds });
        return new TaskStore(options, settings, _time);
    }

    // El fichero de la tarea en claimed/, sin depender de cómo TaskStore arma la ruta.
    private string ClaimedPath(string taskId) =>
        Directory.GetFiles(_dataDir, $"{taskId}.json", SearchOption.AllDirectories)
            .Single(f => Path.GetFileName(Path.GetDirectoryName(f)) == "claimed");

    private static PipelineTask NewTask(string id) => new()
    {
        Id = id,
        Stage = PipelineStage.Ingest,
        PipelineId = "pipe-1",
        JobId = "job-1",
    };
}
