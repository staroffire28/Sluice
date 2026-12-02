using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F2 (paso 2): el ciclo del scheduler del orquestador reenvía la cola de alertas de un solo disparo.
// Las que el propio scheduler ya reintenta en cada sondeo (deduplicadas, snapshot incompleto) no se
// encolan, y si una entrega ya falló en el sondeo la cola espera al siguiente. Un worker no reenvía.
public sealed partial class PipelineSchedulerServiceTests
{
    private string OutboxDir => Path.Combine(_dataDir, "alerts", "outbox");

    private string[] OutboxFiles() =>
        Directory.Exists(OutboxDir) ? [.. Directory.GetFiles(OutboxDir, "*.json").Order(StringComparer.Ordinal)] : [];

    private (PipelineSchedulerService Scheduler, AlertService Alerts) CreateOutboxService(IOptions<AppOptions>? options = null)
    {
        options ??= _options;
        var settings = new SettingsStore(options);
        var tasks = new TaskStore(options, settings);
        var alerts = new AlertService(options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook),
            new AlertDeliveryStatusStore(options), _activity, new AlertOutboxStore(options, _time))
        {
            RetryDelay = TimeSpan.Zero,
        };
        var deadman = new DeadmanService(options, new RecordingHttpClientFactory(new RecordingWebhookHandler()), NullLogger<DeadmanService>.Instance);

        var scheduler = new PipelineSchedulerService(
            options,
            settings,
            _pipelines,
            _orchestration,
            _jobs,
            alerts,
            deadman,
            _catalog,
            new StubAdlsFactory(_adls),
            NullLogger<PipelineSchedulerService>.Instance,
            _activity,
            new OrphanedJobWatchdog(_jobs, tasks),
            new QueueStallWatch(tasks, new WorkerRegistry(options), settings, _time),
            new RunQueueService(_runQueue, new RecordingAuditLog()),
            new PipelineStateStore(options),
            _heartbeat,
            _disk);
        return (scheduler, alerts);
    }

    private static PipelineFailureAlert OutboxFailure(string jobId) => new()
    {
        PipelineId = "pipe-1", JobId = jobId, JobType = "Incremental", Stage = "sql", Message = $"fallo {jobId}",
    };

    [Fact]
    public async Task Poll_reenvia_la_cola_en_orden_tras_recuperarse_el_webhook()
    {
        var (scheduler, alerts) = CreateOutboxService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await alerts.SendPipelineFailureAsync(OutboxFailure("job-a"));
        _time.Advance(TimeSpan.FromSeconds(1));
        await alerts.SendPipelineFailureAsync(OutboxFailure("job-b"));
        Assert.Equal(2, OutboxFiles().Length);

        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(scheduler);
        Assert.Equal(2, _webhook.Bodies.Count);

        _time.Advance(TimeSpan.FromMinutes(1));
        await PollAsync(scheduler);

        var resent = _webhook.Bodies.Skip(2).Select(b => JsonNode.Parse(b)!).ToList();
        Assert.Equal(["job-a", "job-b"], resent.Select(b => b["jobId"]!.GetValue<string>()));
        Assert.All(resent, b => Assert.True(b["delayed"]!.GetValue<bool>()));
        Assert.Empty(OutboxFiles());
    }

    // Familia "no entra": la alerta deduplicada (TrySendPendingAlertAsync) se reintenta en cada sondeo.
    [Fact]
    public async Task Poll_alerta_deduplicada_que_no_llega_no_se_encola()
    {
        _pipelines.Add("pipe-lag", enabled: true);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        var (scheduler, _) = CreateOutboxService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        await PollAsync(scheduler);
        await PollAsync(scheduler);

        Assert.Contains(_webhook.Bodies, b => b.Contains("pipe-lag atrasado"));
        Assert.Empty(OutboxFiles());
    }

    // Familia "no entra": snapshot.incomplete del scheduler (solo cuenta como avisado si llega).
    [Fact]
    public async Task Poll_snapshot_incompleto_que_no_llega_no_se_encola()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot]));
        _adls.Incomplete.Add(snapshot);
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(1));
        var (scheduler, _) = CreateOutboxService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        await PollAsync(scheduler);

        Assert.Contains(_webhook.Bodies, b => b.Contains("snapshot.incomplete"));
        Assert.Empty(OutboxFiles());
    }

    // Si una entrega ya falló en el sondeo no se reenvía nada de la cola (esperaría a otro timeout).
    [Fact]
    public async Task Poll_con_una_entrega_fallida_en_el_sondeo_no_reenvia_la_cola()
    {
        var (scheduler, alerts) = CreateOutboxService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await alerts.SendPipelineFailureAsync(OutboxFailure("job-a"));
        _time.Advance(TimeSpan.FromMinutes(5));
        _pipelines.Add("pipe-lag", enabled: true);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        var before = _webhook.Bodies.Count;

        await PollAsync(scheduler);

        Assert.All(_webhook.Bodies.Skip(before), b => Assert.Contains("pipe-lag atrasado", b));
        Assert.Single(OutboxFiles());
    }

    [Fact]
    public async Task Un_worker_no_reenvia_la_cola()
    {
        var workerOptions = Options.Create(new AppOptions
        {
            DataDir = _dataDir, AlertWebhookUrl = Webhook, ExecutionMode = "distributed", WorkerStage = "sql",
        });
        var (scheduler, alerts) = CreateOutboxService(workerOptions);
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await alerts.SendPipelineFailureAsync(OutboxFailure("job-a"));
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(5));

        await PollAsync(scheduler);

        Assert.Single(_webhook.Bodies);
        Assert.Single(OutboxFiles());
    }
}
