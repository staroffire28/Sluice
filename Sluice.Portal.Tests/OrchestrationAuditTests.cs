using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Auditoría de la orquestación y la cola: cada acción deja UNA entrada con quién actuó, el
// resultado (Ok, Rejected, Error) y el job, y el job guarda quién lo lanzó. La restauración se
// comprueba en ParquetVersionsTests y la corrección automática en AutoRemediationTests.
public sealed class OrchestrationAuditTests : IDisposable
{
    private const string PipelineId = "pipe-audit";

    private static readonly AuditActor User = new(AuditActor.UserSource, "ui", "10.0.0.5 · s:ab12cd34");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-orch-audit-" + Guid.NewGuid().ToString("N"));
    private readonly JobService _jobs;
    private readonly PipelineRunQueue _queue;
    private readonly RecordingAuditLog _audit = new();
    private readonly OrchestrationService _service;

    public OrchestrationAuditTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _jobs = new JobService(new JobStore(options));
        _queue = new PipelineRunQueue(options);
        _service = new OrchestrationService(
            options,
            new SinglePipelineService(PipelineId),
            _jobs,
            new TaskStore(options, new SettingsStore(options)),
            new WorkerRegistry(options),
            new IngestManifestStore(options),
            new ReportStore(options),
            new StubParquetArtifactService(),
            _audit,
            new PipelineStateStore(options),
            new RunQueueService(_queue, _audit));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Run_records_the_actor_and_the_job_keeps_who_triggered_it()
    {
        var job = await _service.RunPipelineAsync(User, PipelineId, JobType.Incremental);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(new AuditEntry(User, "pipeline.run", AuditOutcome.Ok, PipelineId, job.Id, null, $"Ejecución Incremental del pipeline {PipelineId} (job {job.Id})."), entry);
        Assert.Equal(User, _jobs.Get(job.Id)!.TriggeredBy);
    }

    [Fact]
    public async Task Run_on_a_busy_pipeline_is_recorded_as_rejected_for_a_user()
    {
        await _service.RunPipelineAsync(User, PipelineId, JobType.Incremental);

        await Assert.ThrowsAsync<PipelineBusyException>(() => _service.RunPipelineAsync(User, PipelineId, JobType.Reconcile));

        Assert.Equal([AuditOutcome.Ok, AuditOutcome.Rejected], _audit.Entries.Select(e => e.Outcome));
    }

    // El scheduler y la cola reintentan en la siguiente vuelta: un aviso por poll sería ruido.
    [Fact]
    public async Task Busy_rejections_of_the_scheduler_are_not_recorded()
    {
        await _service.RunPipelineAsync(AuditActor.Scheduler, PipelineId, JobType.Incremental);

        await Assert.ThrowsAsync<PipelineBusyException>(() => _service.RunPipelineAsync(AuditActor.Scheduler, PipelineId, JobType.Incremental));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditActor.Scheduler, AuditOutcome.Ok), (entry.Actor, entry.Outcome));
        Assert.Equal("system", entry.Actor.Source);
    }

    [Fact]
    public async Task Run_on_an_unknown_pipeline_is_recorded_as_rejected()
    {
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _service.RunPipelineAsync(User, "no-existe", JobType.Incremental));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.run", AuditOutcome.Rejected, "no-existe"), (entry.Action, entry.Outcome, entry.PipelineId));
        Assert.Contains("Pipeline not found.", entry.Message);
    }

    [Fact]
    public void Queue_records_the_actor_and_keeps_who_asked()
    {
        _service.QueueRun(User, PipelineId, JobType.Force);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.queue", AuditOutcome.Ok, User), (entry.Action, entry.Outcome, entry.Actor));
        Assert.Equal(User, _queue.Get(PipelineId)!.RequestedBy);
    }

    [Fact]
    public void Queueing_twice_is_recorded_as_rejected()
    {
        _service.QueueRun(User, PipelineId, JobType.Force);

        Assert.ThrowsAny<InvalidOperationException>(() => _service.QueueRun(User, PipelineId, JobType.Diff));

        Assert.Equal([AuditOutcome.Ok, AuditOutcome.Rejected], _audit.Entries.Select(e => e.Outcome));
    }

    [Fact]
    public void Dequeue_records_what_was_removed_and_a_rejection_when_there_was_nothing()
    {
        _service.QueueRun(User, PipelineId, JobType.Force);

        Assert.Equal(JobType.Force, _service.DequeueRun(User, PipelineId)!.Type);
        Assert.Null(_service.DequeueRun(User, PipelineId));

        Assert.Equal(
            [("pipeline.queue", AuditOutcome.Ok), ("pipeline.queue.removed", AuditOutcome.Ok), ("pipeline.queue.removed", AuditOutcome.Rejected)],
            _audit.Entries.Select(e => (e.Action, e.Outcome)));
    }

    [Fact]
    public void Dequeue_of_a_run_already_claimed_by_the_scheduler_is_rejected_as_already_starting()
    {
        _service.QueueRun(User, PipelineId, JobType.Force);
        Assert.NotNull(_queue.TryClaim(PipelineId));

        Assert.Null(_service.DequeueRun(User, PipelineId));

        var entry = _audit.Entries[^1];
        Assert.Equal(("pipeline.queue.removed", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
        Assert.Contains("ya está arrancando", entry.Message);
        Assert.NotNull(_queue.Get(PipelineId));
    }

    // Lo lanza la cola, pero el job queda a nombre de quien lo pidió.
    [Fact]
    public async Task Starting_a_queued_run_is_signed_by_the_queue_on_behalf_of_the_requester()
    {
        var queued = new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow, User);

        var job = await _service.StartQueuedAsync(PipelineId, queued);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.queue.started", AuditActor.Queue, AuditOutcome.Ok, job.Id), (entry.Action, entry.Actor, entry.Outcome, entry.JobId));
        Assert.Contains("pedido por ui · 10.0.0.5 · s:ab12cd34", entry.Message);
        Assert.Equal(User, _jobs.Get(job.Id)!.TriggeredBy);
    }

    [Fact]
    public async Task Cancel_records_ok_and_cancelling_a_finished_job_is_a_rejection_that_does_not_throw()
    {
        var job = await _service.RunPipelineAsync(User, PipelineId, JobType.Incremental);

        await _service.CancelAsync(User, job.Id);
        await _service.CancelAsync(User, job.Id);

        var cancels = _audit.Entries.Where(e => e.Action == "job.cancel").ToList();
        Assert.Equal([AuditOutcome.Ok, AuditOutcome.Rejected], cancels.Select(e => e.Outcome));
        Assert.All(cancels, e => Assert.Equal((job.Id, PipelineId), (e.JobId, e.PipelineId)));
    }

    // El reintento lanza un job nuevo por dentro: queda una sola entrada, la del reintento.
    [Fact]
    public async Task Retry_records_one_entry_with_the_new_job()
    {
        _jobs.Create(new Job { Id = "job-failed", PipelineId = PipelineId, Status = JobStatus.Error, FinishedAt = DateTimeOffset.UtcNow });

        var retry = await _service.RetryJobAsync(User, "job-failed");

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.retry", AuditOutcome.Ok, retry.Id, "job-failed"), (entry.Action, entry.Outcome, entry.JobId, entry.Target));
        Assert.Equal(User, _jobs.Get(retry.Id)!.TriggeredBy);
    }

    [Fact]
    public async Task Retry_of_a_job_that_did_not_fail_is_recorded_as_rejected()
    {
        _jobs.Create(new Job { Id = "job-ok", PipelineId = PipelineId, Status = JobStatus.Ok, FinishedAt = DateTimeOffset.UtcNow });

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => _service.RetryJobAsync(User, "job-ok"));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.retry", AuditOutcome.Rejected, PipelineId), (entry.Action, entry.Outcome, entry.PipelineId));
    }

    [Fact]
    public async Task Resync_records_the_tables_as_target()
    {
        var job = await _service.ResyncTableAsync(User, PipelineId, "account", ResyncMode.Remerge);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("table.resync", AuditOutcome.Ok, job.Id, "account"), (entry.Action, entry.Outcome, entry.JobId, entry.Target));
        Assert.Equal(User, _jobs.Get(job.Id)!.TriggeredBy);
    }

    [Fact]
    public async Task Compare_values_records_the_table_as_target()
    {
        var job = await _service.CompareValuesAsync(User, PipelineId, " account ");

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("reconcile.values", AuditOutcome.Ok, job.Id, "account"), (entry.Action, entry.Outcome, entry.JobId, entry.Target));
    }

    [Fact]
    public async Task Reload_from_parquet_records_the_job()
    {
        var job = await _service.ReloadFromParquetAsync(User, PipelineId);

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reload-from-parquet", AuditOutcome.Ok, job.Id), (entry.Action, entry.Outcome, entry.JobId));
        Assert.Equal(User, _jobs.Get(job.Id)!.TriggeredBy);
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
