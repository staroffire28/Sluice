using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Cola parada en distribuido: tareas pendientes de una etapa sin ningún worker vivo de esa etapa. El
// job sigue "en curso", el vigilante de huérfanos no lo toca (su tarea está viva en pending/) y el
// dead-man sigue llegando desde la api: sin este aviso nadie se enteraba.
public sealed class QueueStallWatchTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-queuestall-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly TaskStore _tasks;
    private readonly WorkerRegistry _workers;
    private readonly QueueStallWatch _watch;

    public QueueStallWatchTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var settings = new SettingsStore(options);
        _tasks = new TaskStore(options, settings);
        _workers = new WorkerRegistry(options);
        _watch = new QueueStallWatch(_tasks, _workers, settings, _time);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Pending_tasks_without_a_live_worker_of_their_stage_are_reported_once_after_the_threshold()
    {
        await EnqueueAsync(PipelineStage.Sql);

        Assert.Empty(_watch.Check());
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));
        var stall = Assert.Single(_watch.Check());
        Assert.Equal(PipelineStage.Sql, stall.Stage);
        Assert.Equal(1, stall.PendingTasks);
        Assert.True(stall.FirstNotice);

        _watch.MarkReported(PipelineStage.Sql);
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(_watch.Check());
    }

    // Si el aviso no llegó al webhook, la etapa se vuelve a devolver (ya no como primera vez).
    [Fact]
    public async Task An_undelivered_report_is_returned_again_until_marked()
    {
        await EnqueueAsync(PipelineStage.Sql);
        _watch.Check();
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));
        Assert.True(Assert.Single(_watch.Check()).FirstNotice);

        Assert.False(Assert.Single(_watch.Check()).FirstNotice);
    }

    // Una tarea en cola detrás de un worker ocupado de su etapa es normal: no se avisa.
    [Fact]
    public async Task A_live_worker_of_the_stage_means_the_queue_is_just_waiting()
    {
        await EnqueueAsync(PipelineStage.Sql);
        _workers.RegisterHeartbeat("worker-sql", PipelineStage.Sql, "task-other", "pipe-other", "job-other");

        Assert.Empty(_watch.Check());
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));
        Assert.Empty(_watch.Check());
    }

    // Un worker vivo de otra etapa no saca las tareas de esta.
    [Fact]
    public async Task A_worker_of_another_stage_does_not_count()
    {
        await EnqueueAsync(PipelineStage.Reconcile);
        _workers.SetIdle("worker-ingest", PipelineStage.Ingest);

        _watch.Check();
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));

        Assert.Equal(PipelineStage.Reconcile, Assert.Single(_watch.Check()).Stage);
    }

    // Si vuelve un worker (o se vacía la cola), el episodio termina: un nuevo atasco vuelve a avisar.
    [Fact]
    public async Task The_watch_rearms_when_a_worker_comes_back()
    {
        await EnqueueAsync(PipelineStage.Ingest);
        _watch.Check();
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));
        Assert.Single(_watch.Check());

        _workers.SetIdle("worker-ingest", PipelineStage.Ingest);
        Assert.Empty(_watch.Check());
        Directory.Delete(Path.Combine(_dataDir, "workers"), recursive: true);

        Assert.Empty(_watch.Check());
        _time.Advance(QueueStallWatch.Threshold + TimeSpan.FromMinutes(1));
        Assert.Single(_watch.Check());
    }

    private Task EnqueueAsync(PipelineStage stage) => _tasks.EnqueueAsync(new PipelineTask
    {
        Id = $"task-job-1-{stage.ToString().ToLowerInvariant()}",
        Stage = stage,
        PipelineId = "pipe-1",
        JobId = "job-1",
    });
}
