using Sluice.Portal.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Ejecución en cola: un hueco por pipeline, qué se puede encolar y que nada se sustituye sin saberlo.
// Quién la lanza está en PipelineSchedulerServiceTests.
public sealed class PipelineRunQueueTests : IDisposable
{
    private const string PipelineId = "pipe-queue";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-runqueue-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly PipelineRunQueue _queue;
    private readonly PipelineStore _pipelineStore;
    private readonly PipelineService _pipelines;

    public PipelineRunQueueTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _queue = new PipelineRunQueue(_options);
        _pipelineStore = new PipelineStore(_options);
        _pipelineStore.Save(new PipelineModel { Id = PipelineId, Name = PipelineId, SourceId = "src", DestinationId = "dst" });
        _pipelines = TestPipelines.Create(_options, _pipelineStore, new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider())), _queue);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void The_slot_keeps_the_first_run_until_it_is_removed()
    {
        Assert.Null(_queue.Get(PipelineId));
        var first = new QueuedRun(JobType.Force, new DateTimeOffset(2026, 10, 18, 9, 30, 0, TimeSpan.Zero));

        Assert.Null(_queue.TryEnqueue(PipelineId, first));
        Assert.Equal(first, _queue.TryEnqueue(PipelineId, new QueuedRun(JobType.Diff, DateTimeOffset.UtcNow)));
        Assert.Equal(first, _queue.Get(PipelineId));

        Assert.True(_queue.Remove(PipelineId));
        Assert.False(_queue.Remove(PipelineId));
        Assert.Null(_queue.Get(PipelineId));
    }

    // Reservada para arrancar ya no se puede quitar (Quitar de la cola no dice que la quitó si va a
    // arrancar) y sigue ocupando el hueco; si el arranque se rechaza vuelve a la cola, y al arrancar
    // se descarta.
    [Fact]
    public void A_claimed_run_cannot_be_removed_and_goes_back_to_the_queue_if_released()
    {
        var run = new QueuedRun(JobType.Force, DateTimeOffset.UtcNow);
        Assert.Null(_queue.TryClaim(PipelineId));
        _queue.TryEnqueue(PipelineId, run);

        Assert.Equal(run, _queue.TryClaim(PipelineId));
        Assert.False(_queue.Remove(PipelineId));
        Assert.Equal(run, _queue.Get(PipelineId));
        Assert.Equal(run, _queue.TryEnqueue(PipelineId, new QueuedRun(JobType.Diff, DateTimeOffset.UtcNow)));

        _queue.Release(PipelineId);
        Assert.True(_queue.Remove(PipelineId));

        _queue.TryEnqueue(PipelineId, run);
        _queue.TryClaim(PipelineId);
        _queue.Complete(PipelineId);
        Assert.Null(_queue.Get(PipelineId));
    }

    // Una reserva que una vuelta caída no terminó se retoma: la petición no se pierde.
    [Fact]
    public void A_claim_left_by_a_crashed_poll_is_claimed_again()
    {
        var run = new QueuedRun(JobType.Reconcile, DateTimeOffset.UtcNow);
        _queue.TryEnqueue(PipelineId, run);
        _queue.TryClaim(PipelineId);

        Assert.Equal(run, new PipelineRunQueue(_options).TryClaim(PipelineId));
    }

    // El id llega de la ruta de la API (DELETE /pipelines/{id}/queue): ".." no puede salir de DATA_DIR.
    [Fact]
    public void An_invalid_id_never_reaches_a_file_outside_the_data_dir()
    {
        var queue = new PipelineRunQueue(Options.Create(new AppOptions { DataDir = Path.Combine(_dataDir, "data") }));
        var outside = Path.Combine(_dataDir, "state", "queued_run.json");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "{\"type\":\"force\",\"requestedAt\":\"2026-10-18T10:15:00+00:00\"}");

        Assert.False(queue.Remove(".."));
        Assert.Null(queue.Get(".."));
        Assert.Throws<ArgumentException>(() => queue.TryEnqueue("..", new QueuedRun(JobType.Force, DateTimeOffset.UtcNow)));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void Queueing_the_same_type_again_says_it_is_already_queued()
    {
        var run = Orchestration().QueueRun(AuditActor.Ui(), PipelineId, JobType.Incremental);

        var error = Assert.ThrowsAny<InvalidOperationException>(() => Orchestration().QueueRun(AuditActor.Ui(), PipelineId, JobType.Incremental));

        Assert.Equal("Incremental ya está en cola para este pipeline.", error.Message);
        Assert.Equal(run, _queue.Get(PipelineId));
    }

    // Otra cosa no sustituye lo encolado: se rechaza nombrando lo que hay.
    [Fact]
    public void Queueing_another_type_is_refused_naming_what_is_queued()
    {
        Orchestration().QueueRun(AuditActor.Ui(), PipelineId, JobType.Force);

        var error = Assert.ThrowsAny<InvalidOperationException>(() => Orchestration().QueueRun(AuditActor.Ui(), PipelineId, JobType.Reconcile));

        Assert.Contains("Ya hay Force en cola", error.Message);
        Assert.Equal(JobType.Force, _queue.Get(PipelineId)!.Type);
    }

    // Reintentar y restaurar deciden con el estado del momento en que se confirman.
    [Theory]
    [InlineData(JobType.ResyncTable)]
    [InlineData(JobType.ReloadFromParquet)]
    [InlineData(JobType.CompareValues)]
    public void Only_the_run_menu_actions_can_be_queued(JobType type)
    {
        Assert.ThrowsAny<InvalidOperationException>(() => Orchestration().QueueRun(AuditActor.Ui(), PipelineId, type));
        Assert.Null(_queue.Get(PipelineId));
    }

    [Fact]
    public void A_missing_pipeline_cannot_queue_anything()
    {
        var error = Assert.ThrowsAny<InvalidOperationException>(() => Orchestration().QueueRun(AuditActor.Ui(), "pipe-missing", JobType.Incremental));

        Assert.Equal("Pipeline not found.", error.Message);
        Assert.Null(_queue.Get("pipe-missing"));
    }

    // Otro pipeline creado luego con el mismo id no hereda lo que quedó en cola, ni una reserva que
    // una vuelta caída dejó a medias.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Deleting_the_pipeline_empties_its_queue(bool claimed)
    {
        _queue.TryEnqueue(PipelineId, new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));
        if (claimed)
        {
            _queue.TryClaim(PipelineId);
        }

        Assert.Null(await _pipelines.DeleteAsync(AuditActor.Ui(), PipelineId, wipeState: false));

        Assert.Null(_queue.Get(PipelineId));
    }

    private OrchestrationService Orchestration()
    {
        var jobs = new JobService(new JobStore(_options));
        return new OrchestrationService(
            _options,
            _pipelines,
            jobs,
            new TaskStore(_options, new SettingsStore(_options)),
            new WorkerRegistry(_options),
            new IngestManifestStore(_options),
            new ReportStore(_options),
            new ParquetArtifactService(_pipelines, new UnusedAdlsFactory(), new RecordingAuditLog(), _options, jobs, new TaskStore(_options, new SettingsStore(_options))),
            new RecordingAuditLog(),
            new PipelineStateStore(_options),
            new RunQueueService(_queue, new RecordingAuditLog()));
    }

    private sealed class UnusedAdlsFactory : Sluice.Portal.Services.Adls.IAdlsClientFactory
    {
        public Task<Sluice.Portal.Services.Adls.IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Sluice.Portal.Services.Adls.IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
