using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F1 e I3: un estado ilegible no aborta el poll, y la cola trata un restore a medias como espera.
public sealed partial class PipelineSchedulerServiceTests
{
    [Fact]
    public async Task Poll_estado_corrupto_en_un_pipeline_no_impide_evaluar_los_demas()
    {
        _pipelines.Add("pipe-a", enabled: true);
        _pipelines.Add("pipe-b", enabled: true);
        _catalog.Set("pipe-a", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _catalog.Set("pipe-b", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        new PipelineStateStore(_options).Save(new PipelineState { PipelineId = "pipe-a" });
        var statePath = Assert.Single(Directory.GetFiles(Path.Combine(_dataDir, "pipe-a"), "*.json", SearchOption.AllDirectories));
        File.WriteAllText(statePath, "{ no es json");

        await PollAsync(CreateService());

        Assert.Equal([("pipe-b", JobType.Incremental)], _orchestration.Runs);
        Assert.Contains(_activity.Entries, e => e.Action == "scheduler.error" && e.Message.Contains("pipe-a"));
    }

    [Fact]
    public async Task Poll_lo_encolado_con_un_restore_a_medias_sigue_en_cola_sin_alertar()
    {
        _pipelines.Add("pipe-q", enabled: false);
        _orchestration.RestorePendingFor = "pipe-q";
        _runQueue.TryEnqueue("pipe-q", new QueuedRun(JobType.Force, DateTimeOffset.UtcNow));
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _orchestration.Runs.Count);
        Assert.Equal(JobType.Force, _runQueue.Get("pipe-q")!.Type);
        Assert.Empty(_webhook.Bodies);
        Assert.Single(_activity.Entries, e => e.Action == "restore.pending");
    }

    [Fact]
    public async Task Poll_si_falla_el_evento_de_lo_encolado_no_avisa_de_que_no_arranco()
    {
        _orchestration.Jobs = _jobs;
        _pipelines.Add("pipe-ev", enabled: false);
        _runQueue.TryEnqueue("pipe-ev", new QueuedRun(JobType.Diff, DateTimeOffset.UtcNow));

        await PollAsync(CreateService(new FailingEventsJobService(_jobs)));

        Assert.Equal([("pipe-ev", JobType.Diff)], _orchestration.Runs);
        Assert.NotNull(_jobs.Get("job-pipe-ev"));
        Assert.Null(_runQueue.Get("pipe-ev"));
        Assert.Empty(_webhook.Bodies);
    }

    private PipelineSchedulerService CreateService(IJobService jobs)
    {
        var settings = new SettingsStore(_options);
        var tasks = new TaskStore(_options, settings);
        var alerts = new AlertService(_options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook));
        var deadman = new DeadmanService(_options, new RecordingHttpClientFactory(new RecordingWebhookHandler()), NullLogger<DeadmanService>.Instance);

        return new PipelineSchedulerService(
            _options,
            settings,
            _pipelines,
            _orchestration,
            jobs,
            alerts,
            deadman,
            _catalog,
            new StubAdlsFactory(_adls),
            NullLogger<PipelineSchedulerService>.Instance,
            _activity,
            new OrphanedJobWatchdog(_jobs, tasks),
            new QueueStallWatch(tasks, new WorkerRegistry(_options), settings, _time),
            new RunQueueService(_runQueue, new RecordingAuditLog()),
            new PipelineStateStore(_options),
            _heartbeat,
            _disk);
    }

    // Los jobs de verdad, pero añadir un evento falla (p. ej. IO sobre el volumen).
    private sealed class FailingEventsJobService(IJobService inner) : IJobService
    {
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            inner.List(page, pageSize, pipelineId, status, range);
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => inner.Count(pipelineId, status, range);
        public IReadOnlyList<Job> ListRunning() => inner.ListRunning();
        public Job? Get(string id) => inner.Get(id);
        public Job Create(Job job) => inner.Create(job);
        public Job? Update(string id, Job job) => inner.Update(id, job);
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new IOException("disco lleno");
    }
}
