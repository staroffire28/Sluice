using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F2 (paso 2): con el webhook caído las alertas de un solo disparo se perdían. Ahora se guardan en
// DATA_DIR/alerts/outbox (sin la URL) y el scheduler del orquestador las reenvía con espera creciente
// durante 24 h, marcadas como retrasadas. Lo que su llamante ya reintenta no se encola.
public sealed class AlertOutboxTests : IDisposable
{
    private const string Hook = "https://hooks.example/services/PATHTOKEN123/run?sig=SECRETO123";

    private static readonly IStringLocalizer L = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance)
        .Create(typeof(SharedResource));

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-alert-outbox-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingWebhookHandler _webhook = new();
    private readonly RecordingActivityLog _activity = new();
    private readonly FixedTimeProvider _time = new();

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private string OutboxDir => Path.Combine(_dataDir, "alerts", "outbox");

    private string[] OutboxFiles() =>
        Directory.Exists(OutboxDir) ? [.. Directory.GetFiles(OutboxDir, "*.json").Where(f => f.EndsWith(".json", StringComparison.Ordinal)).Order(StringComparer.Ordinal)] : [];

    private AlertService CreateService(string? webhook = Hook, HttpMessageHandler? handler = null)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = webhook });
        return new AlertService(options, new SettingsStore(options), NullLogger<AlertService>.Instance,
            handler is null ? new RecordingHttpClientFactory(_webhook) : new HandlerFactory(handler),
            new AlertDeliveryStatusStore(options), _activity, new AlertOutboxStore(options, _time))
        {
            RetryDelay = TimeSpan.Zero,
        };
    }

    private static PipelineFailureAlert Failure(string jobId) => new()
    {
        PipelineId = "pipe-1",
        PipelineName = null,
        JobId = jobId,
        JobType = "Incremental",
        Stage = "sql",
        Message = $"fallo del job {jobId}",
    };

    private static JsonObject Body(string body) => JsonNode.Parse(body)!.AsObject();

    // ── Encolado ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Fallo_de_una_alerta_de_un_solo_disparo_deja_un_fichero_con_el_payload_original_y_sin_la_url()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        var result = await service.SendPipelineFailureAsync(Failure("job-1"));

        Assert.False(result.Success);
        var file = Assert.Single(OutboxFiles());
        var raw = File.ReadAllText(file);
        Assert.DoesNotContain("hooks.example", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PATHTOKEN123", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRETO123", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("HTTP 500", raw, StringComparison.OrdinalIgnoreCase);

        var entry = JsonNode.Parse(raw)!;
        Assert.Equal("pipeline.failure", entry["eventType"]!.GetValue<string>());
        // Exactamente lo que se envió (también el pipelineName nulo y el timestamp).
        Assert.True(JsonNode.DeepEquals(Body(_webhook.Bodies[0]), entry["payload"]));
    }

    [Fact]
    public async Task Alerta_de_sistema_y_de_conciliacion_que_fallan_se_encolan()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;

        await service.SendAsync("barrido fallido");
        await service.SendReconcileAlertAsync(new ReconcileAlert
        {
            EventType = "reconcile.divergence", PipelineId = "pipe-1", JobId = "job-r", Message = "divergencia",
        });

        Assert.Equal(2, OutboxFiles().Length);
    }

    [Fact]
    public async Task Una_entrega_correcta_no_encola()
    {
        await CreateService().SendPipelineFailureAsync(Failure("job-ok"));

        Assert.Single(_webhook.Bodies);
        Assert.Empty(OutboxFiles());
    }

    [Fact]
    public async Task Sin_webhook_configurado_no_encola()
    {
        var result = await CreateService(webhook: null).SendPipelineFailureAsync(Failure("job-1"));

        Assert.Equal(AlertDeliveryResult.NotConfigured, result);
        Assert.Empty(OutboxFiles());
    }

    [Fact]
    public async Task La_prueba_de_Ajustes_no_encola()
    {
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        var result = await CreateService().SendTestAlertAsync(Hook);

        Assert.False(result.Success);
        Assert.Empty(OutboxFiles());
    }

    // Lo que el llamante reintenta por su cuenta (las alertas deduplicadas del scheduler) no se encola.
    [Fact]
    public async Task Una_alerta_que_el_llamante_reintenta_no_encola()
    {
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        await CreateService().SendAsync("pipeline atrasado", queueOnFailure: false);

        Assert.Empty(OutboxFiles());
    }

    [Fact]
    public async Task El_snapshot_incompleto_no_encola()
    {
        _webhook.StatusCode = HttpStatusCode.InternalServerError;

        await CreateService().SendSnapshotIncompleteAsync("pipe-1", "Ventas", "2026-06-01T08.00.00Z", "incompleto");

        Assert.Empty(OutboxFiles());
    }

    // Las alertas salen en caminos de fallo: no poder escribir la cola no lanza hacia quien llama.
    [Fact]
    public async Task Un_fallo_al_escribir_la_cola_no_lanza_hacia_quien_llama()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(OutboxDir)!);
        File.WriteAllText(OutboxDir, "un fichero donde iría la carpeta");
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        var service = CreateService();

        var result = await service.SendPipelineFailureAsync(Failure("job-1"));
        await service.SendAsync("otra");

        Assert.False(result.Success);
        Assert.NotNull(service.FailingDelivery());
        Assert.Equal(0, service.QueuedAlerts());
    }

    // Un envío cortado por el apagado se perdía en silencio: ahora queda en la cola, sin tocar el estado.
    [Fact]
    public async Task Un_envio_cortado_por_el_apagado_queda_encolado()
    {
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        var result = await CreateService().SendPipelineFailureAsync(Failure("job-1"), shutdown.Token);

        Assert.False(result.Success);
        Assert.Single(OutboxFiles());
        Assert.Null(new AlertDeliveryStatusStore(Options.Create(new AppOptions { DataDir = _dataDir })).Get());
    }

    // ── Reenvío ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Tras_recuperarse_reenvia_en_orden_con_la_marca_de_retraso_y_borra_los_ficheros()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        foreach (var job in new[] { "job-a", "job-b", "job-c" })
        {
            await service.SendPipelineFailureAsync(Failure(job));
            _time.Advance(TimeSpan.FromSeconds(10));
        }

        var original = _webhook.Bodies.Select(Body).ToList();
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.False(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        var resent = _webhook.Bodies.Skip(3).Select(Body).ToList();
        Assert.Equal(["job-a", "job-b", "job-c"], resent.Select(b => b["jobId"]!.GetValue<string>()));
        Assert.Empty(OutboxFiles());
        for (var i = 0; i < 3; i++)
        {
            Assert.True(resent[i]["delayed"]!.GetValue<bool>());
            Assert.Equal(original[i]["timestamp"]!.GetValue<string>(), resent[i]["timestamp"]!.GetValue<string>());
            var minutes = resent[i]["delayedMinutes"]!.GetValue<int>();
            Assert.Equal($"[Entrega retrasada: {minutes} min] fallo del job {original[i]["jobId"]}", resent[i]["message"]!.GetValue<string>());
        }

        Assert.Equal(5, resent[0]["delayedMinutes"]!.GetValue<int>());
        // El resto del payload no cambia.
        var unchanged = resent[0].DeepClone().AsObject();
        unchanged.Remove("delayed");
        unchanged.Remove("delayedMinutes");
        unchanged["message"] = original[0]["message"]!.DeepClone();
        Assert.True(JsonNode.DeepEquals(original[0], unchanged));
        Assert.True(service.FailingDelivery() is null);
    }

    [Fact]
    public async Task Los_campos_text_y_message_llevan_el_prefijo()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendAsync("barrido fallido");
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(3));

        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        var resent = Body(_webhook.Bodies[^1]);
        Assert.Equal("[Entrega retrasada: 3 min] barrido fallido", resent["text"]!.GetValue<string>());
        Assert.Equal("[Entrega retrasada: 3 min] barrido fallido", resent["message"]!.GetValue<string>());
    }

    // 1, 2, 5... min desde cada intento: no se reintenta antes de tiempo.
    [Fact]
    public async Task Respeta_la_espera_creciente()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        await service.SendPipelineFailureAsync(Failure("job-1"));
        var calls = _webhook.Bodies.Count;

        _time.Advance(TimeSpan.FromSeconds(59));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(calls, _webhook.Bodies.Count);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));
        Assert.Equal(calls + 1, _webhook.Bodies.Count);

        _time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(calls + 1, _webhook.Bodies.Count);

        _time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(calls + 2, _webhook.Bodies.Count);
        Assert.Single(OutboxFiles());
    }

    // Un reenvío que falla no reescribe el fichero con la marca: al llegar lleva un solo prefijo.
    [Fact]
    public async Task Un_reenvio_fallido_no_acumula_prefijos()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        await service.SendAsync("aviso");
        _time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(2));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        var resent = Body(_webhook.Bodies[^1]);
        Assert.Equal("[Entrega retrasada: 3 min] aviso", resent["message"]!.GetValue<string>());
        Assert.Empty(OutboxFiles());
    }

    [Fact]
    public async Task Entrega_como_mucho_el_tope_por_sondeo()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        for (var i = 0; i < AlertService.OutboxMaxPerPoll + 5; i++)
        {
            await service.SendPipelineFailureAsync(Failure($"job-{i:00}"));
            _time.Advance(TimeSpan.FromMilliseconds(5));
        }

        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));
        var before = _webhook.Bodies.Count;

        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        Assert.Equal(AlertService.OutboxMaxPerPoll, _webhook.Bodies.Count - before);
        Assert.Equal("job-00", Body(_webhook.Bodies[before])["jobId"]!.GetValue<string>());
        Assert.Equal(5, OutboxFiles().Length);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Se_para_en_el_primer_5xx_o_429(HttpStatusCode status)
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        for (var i = 0; i < 3; i++)
        {
            await service.SendPipelineFailureAsync(Failure($"job-{i}"));
        }

        _webhook.StatusCode = status;
        _time.Advance(TimeSpan.FromMinutes(1));
        var before = _webhook.Bodies.Count;

        Assert.True(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal(1, _webhook.Bodies.Count - before);
        Assert.Equal(3, OutboxFiles().Length);
    }

    // Red caída (DNS, conexión rechazada) o timeout (el HttpClient cancela sin que lo pida quien llama).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Se_para_en_el_primer_error_de_red_o_timeout(bool timeout)
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        for (var i = 0; i < 3; i++)
        {
            await service.SendPipelineFailureAsync(Failure($"job-{i}"));
        }

        var network = new ThrowingHandler(timeout ? new TaskCanceledException("timeout") : new HttpRequestException("conexión rechazada"));
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.True(await CreateService(handler: network).ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal(1, network.Calls);
        Assert.Equal(3, OutboxFiles().Length);
    }

    // Un 4xx es de ese payload: cuenta el intento, se queda en la cola y se sigue con la siguiente.
    [Fact]
    public async Task Un_4xx_no_bloquea_la_siguiente()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendPipelineFailureAsync(Failure("job-a"));
        _time.Advance(TimeSpan.FromSeconds(1));
        await service.SendPipelineFailureAsync(Failure("job-b"));
        var before = _webhook.Bodies.Count;
        _webhook.OnSend = () => _webhook.StatusCode = _webhook.Bodies.Count == before + 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal(2, _webhook.Bodies.Count - before);
        var left = Assert.Single(OutboxFiles());
        Assert.Contains("job-a", File.ReadAllText(left));
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(left))!["attempts"]!.GetValue<int>());
    }

    // Una URL mal configurada (todo 4xx) no se convierte en un bucle: tope por sondeo y espera creciente.
    [Fact]
    public async Task Todo_4xx_no_hace_mas_llamadas_que_el_tope_y_espera()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.NotFound;
        for (var i = 0; i < AlertService.OutboxMaxPerPoll + 10; i++)
        {
            await service.SendPipelineFailureAsync(Failure($"job-{i:00}"));
        }

        _time.Advance(TimeSpan.FromMinutes(1));
        var before = _webhook.Bodies.Count;
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(AlertService.OutboxMaxPerPoll, _webhook.Bodies.Count - before);

        // Siguiente sondeo: solo las 10 que no se intentaron; las demás esperan sus 2 min.
        before = _webhook.Bodies.Count;
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(10, _webhook.Bodies.Count - before);

        before = _webhook.Bodies.Count;
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(0, _webhook.Bodies.Count - before);
    }

    // Los reenvíos pasan por el mismo estado de entrega: transiciones y recuento del paso 1.
    [Fact]
    public async Task Los_reenvios_actualizan_el_estado_de_entrega()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        await service.SendPipelineFailureAsync(Failure("job-1"));
        Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.failed");

        _time.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Equal(2, service.FailingDelivery()!.FailedSinceLastSuccess);

        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(2));
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        Assert.Null(service.FailingDelivery());
        var recovered = Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.recovered");
        Assert.Contains("se reintentan durante 24 h", recovered.Message);
    }

    // Un 4xx en el reenvío es de ese payload: no deja la entrega global en fallo ni escribe transiciones
    // (si no, una alerta que siempre da 4xx haría alternar el Panel y /health en cada reintento).
    [Fact]
    public async Task Un_4xx_al_reenviar_no_toca_el_estado_global_y_se_entrega_la_siguiente()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendPipelineFailureAsync(Failure("job-a"));
        _time.Advance(TimeSpan.FromSeconds(1));
        await service.SendPipelineFailureAsync(Failure("job-b"));
        _webhook.StatusCode = HttpStatusCode.OK;
        await service.SendAsync("una entrega real que llega");
        Assert.Null(service.FailingDelivery());
        var entries = _activity.Entries.Count;
        var before = _webhook.Bodies.Count;
        _webhook.OnSend = () => _webhook.StatusCode = _webhook.Bodies.Count == before + 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal("job-b", Body(_webhook.Bodies[before + 1])["jobId"]!.GetValue<string>());
        Assert.Null(service.FailingDelivery());
        Assert.Equal(entries, _activity.Entries.Count);
        Assert.Contains("job-a", File.ReadAllText(Assert.Single(OutboxFiles())));
    }

    [Fact]
    public async Task Un_503_al_reenviar_registra_el_fallo_y_para()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendPipelineFailureAsync(Failure("job-a"));
        await service.SendPipelineFailureAsync(Failure("job-b"));
        _webhook.StatusCode = HttpStatusCode.OK;
        await service.SendAsync("una entrega real que llega");
        var failedBefore = _activity.Entries.Count(e => e.Action == "alert.delivery.failed");
        _webhook.StatusCode = HttpStatusCode.ServiceUnavailable;
        _time.Advance(TimeSpan.FromMinutes(1));
        var before = _webhook.Bodies.Count;

        Assert.True(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal(1, _webhook.Bodies.Count - before);
        Assert.NotNull(service.FailingDelivery());
        Assert.Equal(failedBefore + 1, _activity.Entries.Count(e => e.Action == "alert.delivery.failed"));
    }

    [Fact]
    public async Task Un_reenvio_correcto_tras_una_racha_de_fallos_registra_la_recuperacion_una_vez()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.InternalServerError;
        await service.SendPipelineFailureAsync(Failure("job-a"));
        await service.SendPipelineFailureAsync(Failure("job-b"));
        Assert.NotNull(service.FailingDelivery());
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));

        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);

        Assert.Empty(OutboxFiles());
        Assert.Null(service.FailingDelivery());
        Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.recovered");
    }

    [Fact]
    public async Task Sin_webhook_al_reenviar_no_se_intenta_ni_cuenta()
    {
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await CreateService().SendPipelineFailureAsync(Failure("job-1"));
        var before = File.ReadAllText(Assert.Single(OutboxFiles()));
        var calls = _webhook.Bodies.Count;
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.False(await CreateService(webhook: null).ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal(calls, _webhook.Bodies.Count);
        Assert.Equal(before, File.ReadAllText(Assert.Single(OutboxFiles())));
    }

    [Fact]
    public async Task Un_reenvio_cortado_por_el_apagado_deja_el_fichero_como_estaba()
    {
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        var service = CreateService();
        await service.SendPipelineFailureAsync(Failure("job-1"));
        var before = File.ReadAllText(Assert.Single(OutboxFiles()));
        _time.Advance(TimeSpan.FromMinutes(5));
        using var shutdown = new CancellationTokenSource();
        await shutdown.CancelAsync();

        Assert.False(await service.ProcessOutboxAsync(deliver: true, shutdown.Token));

        Assert.Equal(before, File.ReadAllText(Assert.Single(OutboxFiles())));
    }

    // Tras un reinicio (otra instancia sobre el mismo DATA_DIR) la cola se reanuda.
    [Fact]
    public async Task Tras_un_reinicio_la_cola_se_reanuda()
    {
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await CreateService().SendPipelineFailureAsync(Failure("job-1"));
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));

        await CreateService().ProcessOutboxAsync(deliver: true, CancellationToken.None);

        Assert.Equal("job-1", Body(_webhook.Bodies[^1])["jobId"]!.GetValue<string>());
        Assert.True(Body(_webhook.Bodies[^1])["delayed"]!.GetValue<bool>());
        Assert.Empty(OutboxFiles());
    }

    // ── Caducidad, tope e ilegibles ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_las_24_h_caducan_con_una_sola_entrada_agregada()
    {
        var service = CreateService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        for (var i = 0; i < 3; i++)
        {
            await service.SendPipelineFailureAsync(Failure($"job-{i}"));
        }

        var calls = _webhook.Bodies.Count;
        _time.Advance(TimeSpan.FromHours(23) + TimeSpan.FromMinutes(59));
        await service.ProcessOutboxAsync(deliver: false, CancellationToken.None);
        Assert.Equal(3, OutboxFiles().Length);

        _time.Advance(TimeSpan.FromMinutes(1));
        // Caducan aunque no se reenvíe nada en este sondeo (otra entrega ya falló).
        await service.ProcessOutboxAsync(deliver: false, CancellationToken.None);

        Assert.Empty(OutboxFiles());
        Assert.Equal(calls, _webhook.Bodies.Count);
        var expired = Assert.Single(_activity.Entries, e => e.Action == "alert.outbox.expired");
        Assert.Equal("error", expired.Level);
        Assert.Contains("3 alerta(s)", expired.Message);

        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Single(_activity.Entries, e => e.Action == "alert.outbox.expired");
    }

    [Fact]
    public async Task Al_superar_el_tope_se_descarta_la_mas_antigua()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var store = new AlertOutboxStore(options, _time);
        for (var i = 0; i < AlertOutboxStore.MaxEntries; i++)
        {
            store.Enqueue("system.alert", new JsonObject { ["message"] = $"m{i}" });
            _time.Advance(TimeSpan.FromMilliseconds(1));
        }

        var oldest = OutboxFiles()[0];
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await CreateService().SendAsync("la nueva");

        Assert.Equal(AlertOutboxStore.MaxEntries, OutboxFiles().Length);
        Assert.DoesNotContain(oldest, OutboxFiles());
        Assert.Contains("la nueva", File.ReadAllText(OutboxFiles()[^1]));
        var dropped = Assert.Single(_activity.Entries, e => e.Action == "alert.outbox.dropped");
        Assert.Contains("1 alerta(s)", dropped.Message);
    }

    // Un fichero a medio escribir (.tmp) o ilegible no atasca la cola; el ilegible caduca por su nombre.
    [Fact]
    public async Task Un_fichero_ilegible_o_a_medio_escribir_se_ignora_sin_atascar()
    {
        var service = CreateService();
        Directory.CreateDirectory(OutboxDir);
        var stamp = _time.GetUtcNow().UtcDateTime.ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
        var corrupt = Path.Combine(OutboxDir, $"{stamp}-roto.json");
        File.WriteAllText(corrupt, "{ no es json");
        File.WriteAllText(Path.Combine(OutboxDir, $"{stamp}-medio.json.{Guid.NewGuid():N}.tmp"), "{ \"eventType\": ");
        _time.Advance(TimeSpan.FromSeconds(1));
        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendPipelineFailureAsync(Failure("job-1"));
        _webhook.StatusCode = HttpStatusCode.OK;
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await service.ProcessOutboxAsync(deliver: true, CancellationToken.None));

        Assert.Equal("job-1", Body(_webhook.Bodies[^1])["jobId"]!.GetValue<string>());
        Assert.Equal([corrupt], OutboxFiles());

        _time.Advance(AlertOutboxStore.MaxAge);
        await service.ProcessOutboxAsync(deliver: true, CancellationToken.None);
        Assert.Empty(OutboxFiles());
    }

    // ── Textos ────────────────────────────────────────────────────────────────────────────────

    private static string In(string culture, Func<string> run)
    {
        var (previous, previousUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return run();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (previous, previousUi);
        }
    }

    [Fact]
    public void El_aviso_del_Panel_dice_que_se_reintentan_y_cuantas_hay_en_cola()
    {
        Assert.Contains("se reintentan durante 24 h; ahora hay 7 en cola",
            In("es", () => L["Page.Dashboard.AlertDeliveryFailing.Queued", 3, "hoy", 7].Value));
        Assert.Contains("retried for 24 h; 7 queued now",
            In("en", () => L["Page.Dashboard.AlertDeliveryFailing.Queued", 3, "today", 7].Value));
    }

    // Las entradas ya guardadas con la clave anterior siguen pintándose; las nuevas usan la nueva.
    [Fact]
    public void Las_entradas_de_recuperacion_antiguas_y_nuevas_se_pintan_en_ES_y_EN()
    {
        var log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        log.LogSystem("alert.delivery.recovered", "antigua", null, null, "info", "Activity.Alert.DeliveryRecovered.Lost", "hooks.example", "pipeline.failure", 4);
        log.LogSystem("alert.delivery.recovered", "nueva", null, null, "info", "Activity.Alert.DeliveryRecovered.Queued", "hooks.example", "pipeline.failure", 4);
        var entries = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir })).Query(new ActivityLogFilter());
        var old = entries.Single(e => e.Message == "antigua");
        var current = entries.Single(e => e.Message == "nueva");

        Assert.Contains("no se reenvían", In("es", () => EventText.Render(L, old)));
        Assert.Contains("are not resent", In("en", () => EventText.Render(L, old)));
        Assert.Contains("se guardaron y se reintentan durante 24 h", In("es", () => EventText.Render(L, current)));
        Assert.Contains("were kept and are retried for 24 h", In("en", () => EventText.Render(L, current)));
    }

    private sealed class HandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ThrowingHandler(Exception error) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw error;
        }
    }
}
