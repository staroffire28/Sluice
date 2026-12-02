using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Lógica de decisión de un ciclo del scheduler (PollAsync) y la puerta de orquestador.
public sealed partial class PipelineSchedulerServiceTests : IDisposable
{
    private const string Webhook = "https://hook.example/scheduler";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-scheduler-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingOrchestration _orchestration = new();
    private readonly StubCatalog _catalog = new();
    private readonly RecordingActivityLog _activity = new();
    private readonly RecordingWebhookHandler _webhook = new();
    private readonly StubPipelines _pipelines = new();
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly PipelineRunQueue _runQueue;
    private readonly FixedTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly ChangelogOnlyAdlsClient _adls = new();
    private readonly FixedDiskSpaceProbe _disk = new();
    private readonly SchedulerHeartbeat _heartbeat = new();

    public PipelineSchedulerServiceTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = Webhook });
        _jobs = new JobService(new JobStore(_options));
        _runQueue = new PipelineRunQueue(_options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Poll_pipeline_habilitado_con_snapshots_pendientes_arranca_un_job_incremental()
    {
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: ["2026-06-01T08.00.00Z", "2026-06-01T20.00.00Z"]));

        await PollAsync(CreateService());

        var run = Assert.Single(_orchestration.Runs);
        Assert.Equal(("pipe-1", JobType.Incremental), run);
        Assert.Equal(AuditActor.Scheduler, Assert.Single(_orchestration.Actors));
        Assert.Empty(_webhook.Bodies);
    }

    // Pipeline atrasado: un snapshot cerrado hace más del umbral (6 h por defecto) sin procesar.
    // Se mide desde que se cerró (inicio de la carpeta siguiente) y avisa una vez por episodio.
    [Fact]
    public async Task Poll_pipeline_atrasado_alerta_una_vez_y_se_rearma_al_ponerse_al_dia()
    {
        _pipelines.Add("pipe-lag", enabled: true);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        var alert = Assert.Single(_webhook.Bodies);
        Assert.Contains("pipe-lag atrasado", alert);
        Assert.Contains(_activity.Entries, e => e.Action == "pipeline.lag");

        _catalog.Set("pipe-lag", Catalog(pending: []) with { LastProcessedSnapshot = "2026-06-01T08.00.00Z" });
        await PollAsync(service);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count);
    }

    // Con el webhook caído la alerta no cuenta como dada: se reintenta en el siguiente poll hasta que
    // llega, pero el activity log la registra una sola vez por episodio.
    [Fact]
    public async Task Poll_alerta_de_atraso_no_entregada_se_reintenta_en_el_siguiente_poll()
    {
        _pipelines.Add("pipe-lag", enabled: true);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("pipe-lag atrasado")));
        Assert.Single(_activity.Entries, e => e.Action == "pipeline.lag");
    }

    // Con el webhook caído, tras el primer fallo del poll las demás alertas pendientes esperan al
    // siguiente poll, y el aviso de atraso sale después del auto-run para no retrasarlo.
    [Fact]
    public async Task Poll_con_el_webhook_caido_solo_intenta_una_alerta_pendiente_por_poll()
    {
        _pipelines.Add("pipe-lag-a", enabled: true);
        _pipelines.Add("pipe-lag-b", enabled: true);
        _catalog.Set("pipe-lag-a", LagCatalog(closedHoursAgo: 10));
        _catalog.Set("pipe-lag-b", LagCatalog(closedHoursAgo: 10));
        var alertsBeforeRun = new List<int>();
        _orchestration.OnRun = _ => alertsBeforeRun.Add(_webhook.Bodies.Count);
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);

        Assert.Single(_webhook.Bodies);
        Assert.Equal(2, _activity.Entries.Count(e => e.Action == "pipeline.lag"));
        Assert.Equal([0, 1], alertsBeforeRun);

        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(3, _webhook.Bodies.Count);
        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("pipe-lag-a atrasado")));
        Assert.Single(_webhook.Bodies, b => b.Contains("pipe-lag-b atrasado"));
        Assert.Equal(2, _activity.Entries.Count(e => e.Action == "pipeline.lag"));
    }

    // Un ciclo con el catálogo bloqueado (changelog reescribiéndose) no rearma la alerta: el atraso
    // sigue igual y no debe volver a avisar.
    [Fact]
    public async Task Poll_catalogo_bloqueado_no_rearma_la_alerta_de_atraso()
    {
        _pipelines.Add("pipe-lag", enabled: true);
        var service = CreateService();
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        await PollAsync(service);

        _catalog.Set("pipe-lag", Catalog(pending: [], blocked: true) with { LastProcessedSnapshot = "2026-06-01T08.00.00Z" });
        await PollAsync(service);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        await PollAsync(service);

        Assert.Single(_webhook.Bodies);
    }

    // Un umbral enorme (para "desactivarla" sin poner 0) no puede tumbar el ciclo del scheduler.
    [Fact]
    public async Task Poll_umbral_enorme_no_alerta_ni_rompe_el_ciclo()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"pipelineLagAlertHours\": 999999999}");
        _pipelines.Add("pipe-huge", enabled: true);
        _catalog.Set("pipe-huge", LagCatalog(closedHoursAgo: 10));

        await PollAsync(CreateService());

        Assert.Empty(_webhook.Bodies);
        Assert.Single(_orchestration.Runs);
    }

    // Recién cerrado (aunque su nombre sea de hace más que el umbral, por el intervalo de carpetas)
    // o sin nada procesado todavía (carga inicial): no es atraso.
    [Theory]
    [InlineData(2, true)]
    [InlineData(10, false)]
    public async Task Poll_sin_atraso_real_no_alerta(int closedHoursAgo, bool processedBefore)
    {
        _pipelines.Add("pipe-ok", enabled: true);
        var catalog = LagCatalog(closedHoursAgo);
        _catalog.Set("pipe-ok", processedBefore ? catalog : catalog with { LastProcessedSnapshot = null });

        await PollAsync(CreateService());

        Assert.Empty(_webhook.Bodies);
    }

    [Fact]
    public async Task Poll_pipeline_deshabilitado_no_se_ejecuta_ni_se_consulta()
    {
        _pipelines.Add("pipe-off", enabled: false);
        _catalog.Set("pipe-off", Catalog(pending: ["2026-06-01T08.00.00Z"]));

        await PollAsync(CreateService());

        Assert.Empty(_orchestration.Runs);
        Assert.Empty(_catalog.Queried);
    }

    [Fact]
    public async Task Poll_pipeline_con_job_en_curso_no_arranca_otro()
    {
        _pipelines.Add("pipe-busy", enabled: true);
        _pipelines.Add("pipe-free", enabled: true);
        _catalog.Set("pipe-busy", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _catalog.Set("pipe-free", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        // StartedAt reciente: el watchdog (margen de 15 min) no lo da por huérfano.
        _jobs.Create(new Job { Id = "job-busy", PipelineId = "pipe-busy", Status = JobStatus.Running });

        await PollAsync(CreateService());

        Assert.Equal(["pipe-free"], _orchestration.Runs.Select(r => r.PipelineId));
        Assert.DoesNotContain("pipe-busy", _catalog.Queried);
    }

    // Un job huérfano (worker caído entre etapas) se marca como Error: también se avisa por el
    // webhook, no solo en el log de actividad.
    [Fact]
    public async Task Poll_job_huerfano_lo_marca_Error_y_envia_alerta()
    {
        _jobs.Create(new Job
        {
            Id = "job-orphan",
            PipelineId = "pipe-orphan",
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Sql,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-30),
        });

        await PollAsync(CreateService());

        Assert.Equal(JobStatus.Error, _jobs.Get("job-orphan")!.Status);
        var alert = Assert.Single(_webhook.Bodies);
        Assert.Contains("pipeline.failure", alert);
        Assert.Contains("job-orphan", alert);
    }

    // Distribuido: tareas pendientes de una etapa sin ningún worker vivo de esa etapa durante más de
    // 15 min. El job sigue "en curso" y nada avanza; antes nadie se enteraba. Avisa una vez por episodio.
    [Fact]
    public async Task Poll_distribuido_tareas_sin_worker_vivo_alerta_una_vez()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = Webhook, ExecutionMode = "distributed" });
        await new TaskStore(options, new SettingsStore(options)).EnqueueAsync(new PipelineTask
        {
            Id = "task-job-q-sql",
            Stage = PipelineStage.Sql,
            PipelineId = "pipe-q",
            JobId = "job-q",
        });
        var service = CreateService(options);

        await PollAsync(service);
        _time.Advance(TimeSpan.FromMinutes(16));
        await PollAsync(service);
        _time.Advance(TimeSpan.FromMinutes(5));
        await PollAsync(service);

        var alert = Assert.Single(_webhook.Bodies);
        Assert.Contains("Sql", alert);
        Assert.Contains(_activity.Entries, e => e.Action == "queue.stalled");
    }

    [Fact]
    public async Task Poll_distribuido_cola_parada_no_entregada_se_reintenta()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = Webhook, ExecutionMode = "distributed" });
        await new TaskStore(options, new SettingsStore(options)).EnqueueAsync(new PipelineTask
        {
            Id = "task-job-q-sql",
            Stage = PipelineStage.Sql,
            PipelineId = "pipe-q",
            JobId = "job-q",
        });
        var service = CreateService(options);

        await PollAsync(service);
        _time.Advance(TimeSpan.FromMinutes(16));
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Cola parada")));
        Assert.Single(_activity.Entries, e => e.Action == "queue.stalled");
    }

    [Fact]
    public async Task Poll_catalogo_bloqueado_o_sin_pendientes_no_arranca_job()
    {
        _pipelines.Add("pipe-blocked", enabled: true);
        _pipelines.Add("pipe-idle", enabled: true);
        _catalog.Set("pipe-blocked", Catalog(pending: ["2026-06-01T08.00.00Z"], blocked: true));
        _catalog.Set("pipe-idle", Catalog(pending: []));

        await PollAsync(CreateService());

        Assert.Empty(_orchestration.Runs);
        Assert.Equal(["pipe-blocked", "pipe-idle"], _catalog.Queried.Order());
    }

    [Fact]
    public async Task Poll_fallo_en_un_pipeline_no_detiene_a_los_demas_y_dispara_alerta()
    {
        _pipelines.Add("pipe-bad", enabled: true);
        _pipelines.Add("pipe-good", enabled: true);
        _catalog.Set("pipe-bad", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _catalog.Set("pipe-good", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _orchestration.FailFor = "pipe-bad";

        await PollAsync(CreateService());

        Assert.Equal(["pipe-bad", "pipe-good"], _orchestration.Runs.Select(r => r.PipelineId));
        var error = Assert.Single(_activity.Entries, e => e.Action == "scheduler.error");
        Assert.Equal("error", error.Level);
        Assert.Contains("pipe-bad", error.Message);
        Assert.All(_orchestration.Actors, actor => Assert.Equal(AuditActor.Scheduler, actor));

        await _webhook.WaitForRequestsAsync(1);
        var body = Assert.Single(_webhook.Bodies);
        Assert.Contains("Scheduler failed for pipe-bad", body);
    }

    [Fact]
    public async Task Poll_stall_del_changelog_alerta_una_sola_vez_dentro_de_la_ventana()
    {
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: []));
        _catalog.Stalled = true;
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        await _webhook.WaitForRequestsAsync(1);
        var body = Assert.Single(_webhook.Bodies);
        // System.Text.Json escapa las comillas simples ('): se comprueba sin ellas.
        Assert.Contains("Changelog stall detected for source", body);
        Assert.Contains("src-pipe-1", body);
    }

    [Fact]
    public async Task Poll_stall_del_changelog_no_entregado_se_reintenta()
    {
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: []));
        _catalog.Stalled = true;
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Changelog stall detected")));
    }

    // Un restore a medias retiene el pipeline: no es un fallo del scheduler (ni scheduler.error ni
    // cuenta para el dead-man) y avisa una sola vez por episodio, aunque el poll se repita.
    [Fact]
    public async Task Poll_con_un_restore_a_medias_retiene_el_pipeline_sin_error_y_alerta_una_vez()
    {
        var pinged = new RecordingWebhookHandler();
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = Webhook, DeadmanPingUrl = "https://ping.example/hb" });
        var deadman = new DeadmanService(options, new RecordingHttpClientFactory(pinged), NullLogger<DeadmanService>.Instance);
        _pipelines.Add("pipe-hold", enabled: true);
        _catalog.Set("pipe-hold", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        new PipelineStateStore(_options).Save(new PipelineState
        {
            PipelineId = "pipe-hold",
            RestoreInProgress = new() { Snapshot = "2026-05-30T08.00.00Z" },
        });
        _orchestration.RestorePendingFor = "pipe-hold";
        var service = CreateService(options, deadman);

        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _orchestration.Runs.Count);
        Assert.DoesNotContain(_activity.Entries, e => e.Action == "scheduler.error");
        Assert.Equal("warning", Assert.Single(_activity.Entries, e => e.Action == "restore.pending").Level);
        await _webhook.WaitForRequestsAsync(1);
        Assert.Contains("2026-05-30T08.00.00Z", Assert.Single(_webhook.Bodies));
        Assert.Equal(2, pinged.Bodies.Count);
    }

    // El ping va al final del ciclo: si va al principio, un scheduler que falla en cada poll sigue en verde.
    [Fact]
    public async Task Poll_ping_al_deadman_despues_de_agendar()
    {
        var pinged = new RecordingWebhookHandler();
        var options = Options.Create(new AppOptions { DataDir = _dataDir, DeadmanPingUrl = "https://ping.example/hb" });
        var deadman = new DeadmanService(options, new RecordingHttpClientFactory(pinged), NullLogger<DeadmanService>.Instance);
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        int? pingsWhenRunning = null;
        _orchestration.OnRun = _ => pingsWhenRunning = pinged.Bodies.Count;

        await PollAsync(CreateService(deadman: deadman));

        Assert.Equal(0, pingsWhenRunning);
        Assert.Single(pinged.Bodies);
        Assert.True(deadman.LastPing!.Success);
    }

    [Fact]
    public async Task Poll_que_lanza_excepcion_no_hace_ping_al_deadman()
    {
        var pinged = new RecordingWebhookHandler();
        var options = Options.Create(new AppOptions { DataDir = _dataDir, DeadmanPingUrl = "https://ping.example/hb" });
        _pipelines.ThrowOnList = true;

        await Assert.ThrowsAsync<IOException>(() => PollAsync(CreateService(deadman: new DeadmanService(options, new RecordingHttpClientFactory(pinged), NullLogger<DeadmanService>.Instance))));

        Assert.Empty(pinged.Bodies);
    }

    // Origen caído o credenciales caducadas: fallan todos los pipelines en cada poll y el scheduler
    // no agenda nada, así que el deadman no debe seguir en verde.
    [Fact]
    public async Task Poll_en_el_que_fallan_todos_los_pipelines_no_hace_ping_al_deadman()
    {
        var pinged = new RecordingWebhookHandler();
        var options = Options.Create(new AppOptions { DataDir = _dataDir, DeadmanPingUrl = "https://ping.example/hb" });
        _pipelines.Add("pipe-1", enabled: true);
        _pipelines.Add("pipe-2", enabled: true);

        await PollAsync(CreateService(deadman: new DeadmanService(options, new RecordingHttpClientFactory(pinged), NullLogger<DeadmanService>.Instance)));

        Assert.Equal(["pipe-1", "pipe-2"], _catalog.Queried);
        Assert.Empty(pinged.Bodies);
    }

    // El fallo de un solo pipeline ya manda su propia alerta: el resto sigue agendándose y el ping sale.
    [Fact]
    public async Task Poll_en_el_que_falla_un_solo_pipeline_sigue_haciendo_ping_al_deadman()
    {
        var pinged = new RecordingWebhookHandler();
        var options = Options.Create(new AppOptions { DataDir = _dataDir, DeadmanPingUrl = "https://ping.example/hb" });
        _pipelines.Add("pipe-1", enabled: true);
        _pipelines.Add("pipe-2", enabled: true);
        _catalog.Set("pipe-2", Catalog(pending: []));

        await PollAsync(CreateService(deadman: new DeadmanService(options, new RecordingHttpClientFactory(pinged), NullLogger<DeadmanService>.Instance)));

        Assert.Single(pinged.Bodies);
    }

    [Fact]
    public async Task Nodo_worker_no_agenda_ExecuteAsync_termina_sin_sondear()
    {
        var workerOptions = Options.Create(new AppOptions { DataDir = _dataDir, ExecutionMode = "distributed", WorkerStage = "ingest" });
        _pipelines.Add("pipe-1", enabled: true);
        using var service = CreateService(workerOptions);

        await service.StartAsync(CancellationToken.None);

        // En un worker ExecuteAsync retorna enseguida (en un orquestador queda esperando el primer poll).
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(service.ExecuteTask.IsCompletedSuccessfully);
        Assert.Empty(_orchestration.Runs);
        Assert.Equal(0, _pipelines.ListCalls);
    }

    [Fact]
    public async Task Nodo_orquestador_espera_el_primer_poll_y_se_detiene_limpio()
    {
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        using var service = CreateService();

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(service.ExecuteTask!.IsCompleted); // espera el primer poll (>= 1 min)

        await service.StopAsync(CancellationToken.None);

        Assert.True(service.ExecuteTask.IsCompleted);
        Assert.False(service.ExecuteTask.IsFaulted);
        Assert.Empty(_orchestration.Runs);
    }

    // Lo encolado con el pipeline ocupado arranca en cuanto queda libre, antes que el auto-run (que ya
    // no consulta el catálogo: el pipeline tiene un job en curso), y deja constancia en el job.
    [Fact]
    public async Task Poll_lanza_lo_encolado_antes_que_el_auto_run()
    {
        _orchestration.Jobs = _jobs;
        _pipelines.Add("pipe-q", enabled: true);
        _catalog.Set("pipe-q", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _runQueue.TryEnqueue("pipe-q", new QueuedRun(JobType.Force, new DateTimeOffset(2026, 10, 18, 9, 30, 0, TimeSpan.Zero)));

        await PollAsync(CreateService());

        Assert.Equal([("pipe-q", JobType.Force)], _orchestration.Runs);
        Assert.Null(_runQueue.Get("pipe-q"));
        Assert.Empty(_catalog.Queried);
        Assert.Contains(_jobs.Get("job-pipe-q")!.Events, e => e.Message == "Lanzado desde la cola (pedido el 2026-10-18 09:30 UTC).");
        Assert.Equal(AuditActor.Queue, Assert.Single(_orchestration.Actors));
    }

    // La ejecución manual no depende del scheduler del pipeline, así que lo encolado tampoco.
    [Fact]
    public async Task Poll_lanza_lo_encolado_aunque_el_scheduler_del_pipeline_este_desactivado()
    {
        _orchestration.Jobs = _jobs;
        _pipelines.Add("pipe-off", enabled: false);
        _runQueue.TryEnqueue("pipe-off", new QueuedRun(JobType.Reconcile, DateTimeOffset.UtcNow));

        await PollAsync(CreateService());

        Assert.Equal([("pipe-off", JobType.Reconcile)], _orchestration.Runs);
        Assert.Null(_runQueue.Get("pipe-off"));
    }

    [Fact]
    public async Task Poll_con_el_pipeline_aun_ocupado_deja_lo_encolado_esperando()
    {
        _pipelines.Add("pipe-busy", enabled: false);
        _jobs.Create(new Job { Id = "job-busy", PipelineId = "pipe-busy", Status = JobStatus.Running });
        _runQueue.TryEnqueue("pipe-busy", new QueuedRun(JobType.Incremental, DateTimeOffset.UtcNow));

        await PollAsync(CreateService());

        Assert.Empty(_orchestration.Runs);
        Assert.Equal(JobType.Incremental, _runQueue.Get("pipe-busy")!.Type);
    }

    // Un job cancelado cuyo stage aún se detiene: no cuenta como en curso, pero el arranque se rechaza.
    // Sigue en cola, sin alertar, para el próximo poll.
    [Fact]
    public async Task Poll_si_el_arranque_choca_con_un_job_que_se_detiene_sigue_en_cola()
    {
        _pipelines.Add("pipe-stop", enabled: false);
        _orchestration.BusyFor = "pipe-stop";
        _runQueue.TryEnqueue("pipe-stop", new QueuedRun(JobType.Diff, DateTimeOffset.UtcNow));

        await PollAsync(CreateService());

        Assert.Single(_orchestration.Runs);
        Assert.Equal(JobType.Diff, _runQueue.Get("pipe-stop")!.Type);
        Assert.Empty(_webhook.Bodies);
    }

    // Como un Run manual que no arranca: se avisa y se quita, para no reintentarlo y alertar en cada poll.
    [Fact]
    public async Task Poll_si_lo_encolado_no_puede_arrancar_se_quita_y_se_avisa()
    {
        _pipelines.Add("pipe-bad", enabled: false);
        _orchestration.FailFor = "pipe-bad";
        _runQueue.TryEnqueue("pipe-bad", new QueuedRun(JobType.Force, DateTimeOffset.UtcNow));
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        Assert.Single(_orchestration.Runs);
        Assert.Null(_runQueue.Get("pipe-bad"));
        Assert.Contains("No se pudo lanzar Force en cola del pipeline pipe-bad: boom", Assert.Single(_webhook.Bodies));
        Assert.Equal(AuditActor.Queue, Assert.Single(_orchestration.Actors));
    }

    // Quitar de la cola mientras el scheduler la lanza: ya está reservada, así que no se quita (la UI
    // avisa de que ya arrancó) y el job arranca.
    [Fact]
    public async Task Poll_quitar_de_la_cola_mientras_arranca_no_la_quita()
    {
        _orchestration.Jobs = _jobs;
        _pipelines.Add("pipe-race", enabled: false);
        _runQueue.TryEnqueue("pipe-race", new QueuedRun(JobType.Force, DateTimeOffset.UtcNow));
        bool? removed = null;
        _orchestration.OnRun = id => removed = _runQueue.Remove(id);

        await PollAsync(CreateService());

        Assert.False(removed);
        Assert.Equal([("pipe-race", JobType.Force)], _orchestration.Runs);
        Assert.Null(_runQueue.Get("pipe-race"));
    }

    // El proceso cayó con la petición reservada y sin job creado: la siguiente vuelta la lanza.
    [Fact]
    public async Task Poll_retoma_una_reserva_que_una_vuelta_caida_no_termino()
    {
        _orchestration.Jobs = _jobs;
        _pipelines.Add("pipe-crash", enabled: false);
        _runQueue.TryEnqueue("pipe-crash", new QueuedRun(JobType.Diff, DateTimeOffset.UtcNow));
        _runQueue.TryClaim("pipe-crash");

        await PollAsync(CreateService());

        Assert.Equal([("pipe-crash", JobType.Diff)], _orchestration.Runs);
        Assert.Null(_runQueue.Get("pipe-crash"));
    }

    // Un fichero de cola corrupto (editado a mano) se descarta: no puede tumbar el poll de todos.
    [Fact]
    public async Task Poll_con_una_cola_corrupta_la_descarta_y_sigue_con_el_resto()
    {
        _pipelines.Add("pipe-corrupt", enabled: false);
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        var path = Path.Combine(_dataDir, "pipe-corrupt", "state", "queued_run.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ no es json");

        await PollAsync(CreateService());

        Assert.Equal([("pipe-1", JobType.Incremental)], _orchestration.Runs);
        Assert.False(File.Exists(path));
    }

    // S1: snapshot cerrado pero incompleto. Antes el scheduler creaba en cada poll un job que paraba
    // en él y cerraba Ok, sin ninguna alerta.
    [Fact]
    public async Task Poll_snapshot_incompleto_no_lanza_job_y_lo_anota_sin_alertar_durante_la_gracia()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot, "2026-06-01T20.00.00Z"]));
        _adls.Incomplete.Add(snapshot);

        await PollAsync(CreateService());

        Assert.Empty(_orchestration.Runs);
        Assert.Empty(_webhook.Bodies);
        var incomplete = State("pipe-inc").IncompleteSnapshot!;
        Assert.Equal(snapshot, incomplete.Name);
        Assert.Null(incomplete.LastAlertedAt);
    }

    [Fact]
    public async Task Poll_snapshot_incompleto_tras_la_gracia_avisa_como_warning_y_repite_cada_24_h()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot]));
        _adls.Incomplete.Add(snapshot);
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(1));
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        using (var doc = JsonDocument.Parse(Assert.Single(_webhook.Bodies)))
        {
            Assert.Equal("snapshot.incomplete", doc.RootElement.GetProperty("eventType").GetString());
            Assert.Equal("warning", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal(snapshot, doc.RootElement.GetProperty("snapshot").GetString());
            Assert.Equal("pipe-inc", doc.RootElement.GetProperty("pipelineId").GetString());
        }

        Assert.Single(_activity.Entries, e => e.Action == "snapshot.incomplete" && e.Level == "warning");
        Assert.NotNull(State("pipe-inc").IncompleteSnapshot!.LastAlertedAt);
        Assert.Empty(_orchestration.Runs);

        // Un día después sigue igual: se repite, también con un scheduler nuevo (va en el estado).
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(30), alertedAgo: TimeSpan.FromHours(25));
        await PollAsync(CreateService());

        Assert.Equal(2, _webhook.Bodies.Count);
    }

    [Fact]
    public async Task Poll_snapshot_incompleto_con_el_webhook_caido_no_cuenta_como_avisado()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot]));
        _adls.Incomplete.Add(snapshot);
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(1));
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        Assert.Null(State("pipe-inc").IncompleteSnapshot!.LastAlertedAt);

        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count);
        Assert.NotNull(State("pipe-inc").IncompleteSnapshot!.LastAlertedAt);
        Assert.Single(_activity.Entries, e => e.Action == "snapshot.incomplete");
    }

    [Fact]
    public async Task Poll_snapshot_que_se_completa_lanza_el_job_y_rearma_el_aviso()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot]));
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(3), alertedAgo: TimeSpan.FromHours(2));

        await PollAsync(CreateService());

        Assert.Equal([("pipe-inc", JobType.Incremental)], _orchestration.Runs);
        Assert.Null(State("pipe-inc").IncompleteSnapshot);
    }

    // El pipeline avanzó y ahora frena otro snapshot: la gracia vuelve a empezar.
    [Fact]
    public async Task Poll_otro_snapshot_incompleto_rearma_la_gracia()
    {
        const string next = "2026-06-02T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [next]));
        _adls.Incomplete.Add(next);
        SeedIncomplete("pipe-inc", "2026-06-01T08.00.00Z", seenAgo: TimeSpan.FromHours(3), alertedAgo: TimeSpan.FromHours(2));

        await PollAsync(CreateService());

        Assert.Empty(_webhook.Bodies);
        var incomplete = State("pipe-inc").IncompleteSnapshot!;
        Assert.Equal(next, incomplete.Name);
        Assert.Null(incomplete.LastAlertedAt);
        Assert.True(DateTimeOffset.UtcNow - incomplete.FirstSeenAt < TimeSpan.FromMinutes(1));
    }

    // Un reset mientras sale la alerta: el scheduler no debe devolver la copia leída antes del envío
    // (snapshot procesado ni marca) ni anotar el aviso en una marca que ya no existe.
    [Fact]
    public async Task Poll_snapshot_incompleto_no_pisa_el_estado_cambiado_durante_el_envio()
    {
        const string snapshot = "2026-06-01T08.00.00Z";
        _pipelines.Add("pipe-inc", enabled: true);
        _catalog.Set("pipe-inc", Catalog(pending: [snapshot]));
        _adls.Incomplete.Add(snapshot);
        SeedIncomplete("pipe-inc", snapshot, seenAgo: TimeSpan.FromHours(1));
        _webhook.OnSend = () => new PipelineStateStore(_options).Save(new PipelineState
        {
            PipelineId = "pipe-inc",
            LastProcessedSnapshot = "2026-05-31T20.00.00Z",
        });

        await PollAsync(CreateService());

        Assert.Single(_webhook.Bodies);
        var state = State("pipe-inc");
        Assert.Equal("2026-05-31T20.00.00Z", state.LastProcessedSnapshot);
        Assert.Null(state.IncompleteSnapshot);
    }

    private PipelineState State(string pipelineId) => new PipelineStateStore(_options).GetOrCreate(pipelineId);

    private void SeedIncomplete(string pipelineId, string snapshot, TimeSpan seenAgo, TimeSpan? alertedAgo = null) =>
        new PipelineStateStore(_options).Save(new PipelineState
        {
            PipelineId = pipelineId,
            IncompleteSnapshot = new IncompleteSnapshot
            {
                Name = snapshot,
                FirstSeenAt = DateTimeOffset.UtcNow - seenAgo,
                LastAlertedAt = alertedAgo is { } ago ? DateTimeOffset.UtcNow - ago : null,
            },
        });

    private static Task PollAsync(PipelineSchedulerService service) =>
        service.PollAsync(CancellationToken.None);

    private PipelineSchedulerService CreateService(IOptions<AppOptions>? options = null, DeadmanService? deadman = null)
    {
        options ??= _options;
        var settings = new SettingsStore(options);
        var tasks = new TaskStore(options, settings);
        var alerts = new AlertService(options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook));
        deadman ??= new DeadmanService(options, new RecordingHttpClientFactory(new RecordingWebhookHandler()), NullLogger<DeadmanService>.Instance);

        return new PipelineSchedulerService(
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
    }

    // Un snapshot pendiente con nombre de hace 20 h que se cerró hace closedHoursAgo (empezó la
    // carpeta siguiente), sobre un pipeline que ya procesó snapshots anteriores.
    private static SnapshotCatalogResult LagCatalog(int closedHoursAgo)
    {
        static string Folder(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var pending = Folder(now.AddHours(-20));
        var next = Folder(now.AddHours(-closedHoursAgo));
        return Catalog(pending: [pending]) with
        {
            LastProcessedSnapshot = Folder(now.AddHours(-40)),
            Snapshots = [new SnapshotEntry(pending, "pending"), new SnapshotEntry(next, "unclosed")],
        };
    }

    private static SnapshotCatalogResult Catalog(IReadOnlyList<string> pending, bool blocked = false) =>
        new(
            SettledSnapshot: null,
            LastProcessedSnapshot: null,
            ChangelogLastModified: null,
            IsChangelogStalled: false,
            Snapshots: [],
            PendingSnapshots: pending,
            UnclosedSnapshots: [],
            Blocked: blocked,
            BlockReason: blocked ? "snapshot sin cerrar" : null,
            EligibleRetentionPurgeCount: 0,
            RetentionDryRun: true);

    private sealed class StubPipelines : IPipelineService
    {
        private readonly List<PipelineModel> _items = [];

        public int ListCalls { get; private set; }

        public void Add(string id, bool enabled) =>
            _items.Add(new PipelineModel { Id = id, Name = id, SourceId = $"src-{id}", DestinationId = $"dst-{id}", Enabled = enabled });

        // Simula un fallo que el ciclo no captura (p. ej. IO sobre el volumen al listar los pipelines).
        public bool ThrowOnList { get; set; }

        public IReadOnlyList<PipelineModel> List()
        {
            ListCalls++;
            return ThrowOnList ? throw new IOException("volumen no disponible") : _items;
        }

        public PipelineModel? Get(string id) => _items.FirstOrDefault(p => p.Id == id);
        public PipelineModel Create(AuditActor actor, PipelineModel pipeline) => throw new NotSupportedException();
        public Task<PipelineModel?> UpdateAsync(AuditActor actor, string id, PipelineModel pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineModel? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }

    private sealed class StubCatalog : ISnapshotCatalogService
    {
        private readonly Dictionary<string, SnapshotCatalogResult> _catalogs = [];

        public List<string> Queried { get; } = [];
        public bool Stalled { get; set; }

        public void Set(string pipelineId, SnapshotCatalogResult catalog) => _catalogs[pipelineId] = catalog;

        public Task<SnapshotCatalogResult> GetCatalogAsync(string pipelineId, CancellationToken cancellationToken = default)
        {
            Queried.Add(pipelineId);
            return Task.FromResult(_catalogs[pipelineId]);
        }

        public Task<SnapshotRetentionPreviewResult> GetRetentionPreviewAsync(string pipelineId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public bool IsChangelogStalled(DateTimeOffset? changelogLastModified, DateTimeOffset now) => Stalled;
    }

    private sealed class RecordingOrchestration : IOrchestrationService
    {
        public List<(string PipelineId, JobType Type)> Runs { get; } = [];
        public List<AuditActor> Actors { get; } = [];
        public string? FailFor { get; set; }
        public string? BusyFor { get; set; }
        public string? RestorePendingFor { get; set; }

        // Lo que pasa mientras se crea el job (p. ej. un clic en Quitar de la cola).
        public Action<string>? OnRun { get; set; }

        // Guarda el job creado, como el real (y así se pueden añadir eventos), solo para los tests de la cola.
        public JobService? Jobs { get; set; }

        public Task<Job> RunPipelineAsync(AuditActor actor, string pipelineId, JobType type, CancellationToken cancellationToken = default)
        {
            Runs.Add((pipelineId, type));
            Actors.Add(actor);
            OnRun?.Invoke(pipelineId);
            if (pipelineId == FailFor)
            {
                throw new InvalidOperationException("boom");
            }

            if (pipelineId == BusyFor)
            {
                throw new PipelineBusyException("se está deteniendo");
            }

            if (pipelineId == RestorePendingFor)
            {
                throw new RestorePendingException("2026-05-30T08.00.00Z");
            }

            var job = new Job { Id = $"job-{pipelineId}", PipelineId = pipelineId, Type = type, Status = JobStatus.Running };
            Jobs?.Create(job);
            return Task.FromResult(job);
        }

        public Task<Job> StartQueuedAsync(string pipelineId, QueuedRun queued, CancellationToken cancellationToken = default) =>
            RunPipelineAsync(AuditActor.Queue, pipelineId, queued.Type, cancellationToken);

        public object GetMode() => throw new NotSupportedException();
        public object GetQueueCounts() => throw new NotSupportedException();
        public QueueSnapshot GetQueueSnapshot() => throw new NotSupportedException();
        public IReadOnlyList<WorkerStatus> GetWorkers() => throw new NotSupportedException();
        public IReadOnlyList<Job> GetActiveJobs() => throw new NotSupportedException();
        public Task<Job> RetryJobAsync(AuditActor actor, string jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Job> ResyncTableAsync(AuditActor actor, string pipelineId, string entity, ResyncMode mode, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Job> ReloadFromParquetAsync(AuditActor actor, string pipelineId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task CancelAsync(AuditActor actor, string jobId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubAdlsFactory(ChangelogOnlyAdlsClient client) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // El scheduler solo consulta la fecha del changelog para detectar stalls.
    private sealed class ChangelogOnlyAdlsClient : IAdlsClient
    {
        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<DateTimeOffset?>(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));

        public Task TestAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        // Snapshots cerrados pero con el volcado a medias.
        public HashSet<string> Incomplete { get; } = [];

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(Incomplete.Contains(snapshot)
                ? new SnapshotIntegrity(false, null, $"Snapshot {snapshot} has no non-empty CSV in any entity.")
                : new SnapshotIntegrity(true, null, null));
        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> ReadEntityCsvContentAsync(string snapshot, string entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<long> CountEntityCsvRowsAsync(string snapshot, string entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<string> StreamEntityCsvLinesAsync(string snapshot, string entity, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
