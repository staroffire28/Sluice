using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

public class AlertServiceTests : IDisposable
{
    private readonly string _dataDir;
    private readonly TestHttpHandler _handler = new();

    public AlertServiceTests()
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

    private const string Hook = "https://hooks.example/run?sig=SECRETO123";

    private readonly RecordingActivityLog _activity = new();

    private AlertService CreateService(AppOptions? options = null, AppSettings? settings = null, ILogger<AlertService>? logger = null)
    {
        var store = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        if (settings is not null)
        {
            store.Save(settings);
        }

        var factory = new TestHttpClientFactory(_handler);
        var appOptions = options ?? new AppOptions();
        appOptions.DataDir = _dataDir;
        return new AlertService(
            Options.Create(appOptions),
            store,
            logger ?? NullLogger<AlertService>.Instance,
            factory,
            activity: _activity)
        {
            RetryDelay = TimeSpan.Zero,
        };
    }

    private AlertService CreateEnabledService() =>
        CreateService(settings: new AppSettings { AlertEnabled = true, AlertWebhookUrl = Hook });

    private AlertDeliveryStatus? ReadStatus() =>
        new AlertDeliveryStatusStore(Options.Create(new AppOptions { DataDir = _dataDir })).Get();

    // Respuestas sucesivas del webhook falso: cada llamada consume la siguiente (la última se repite).
    private void Respond(params Func<HttpResponseMessage>[] responses)
    {
        var calls = 0;
        _handler.ResponseFactory = () => responses[Math.Min(calls++, responses.Length - 1)]();
    }

    // 4xx: el receptor rechaza el aviso; reintentar al momento no lo arregla.
    [Fact]
    public async Task Entrega_4xx_falla_sin_reintento_y_guarda_el_cuerpo_recortado()
    {
        Respond(() => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("invalid_payload" + new string('x', 5000)) });

        var result = await CreateEnabledService().SendAsync("boom");

        Assert.False(result.Success);
        Assert.Equal(400, result.StatusCode);
        Assert.StartsWith("HTTP 400: invalid_payload", result.Detail);
        Assert.True(result.Detail!.Length < 400, $"Detail de {result.Detail.Length} caracteres");
        Assert.Equal(1, _handler.RequestCount);
        var status = ReadStatus()!;
        Assert.False(status.LastSucceeded);
        Assert.Equal(400, status.LastStatusCode);
        Assert.Equal("system.alert", status.LastEventType);
    }

    [Fact]
    public async Task Entrega_5xx_se_reintenta_una_vez_y_vale_si_el_reintento_llega()
    {
        Respond(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), () => new HttpResponseMessage(HttpStatusCode.Accepted));

        var result = await CreateEnabledService().SendAsync("boom");

        Assert.True(result.Success);
        Assert.Equal(2, _handler.RequestCount);
        Assert.True(ReadStatus()!.LastSucceeded);
    }

    [Fact]
    public async Task Entrega_5xx_que_persiste_falla_tras_un_solo_reintento()
    {
        Respond(() => new HttpResponseMessage(HttpStatusCode.InternalServerError));

        var result = await CreateEnabledService().SendAsync("boom");

        Assert.False(result.Success);
        Assert.Equal(500, result.StatusCode);
        Assert.Equal(2, _handler.RequestCount);
    }

    // HttpClient avisa del timeout con TaskCanceledException sin que quien llama haya cancelado.
    [Fact]
    public async Task Entrega_con_timeout_se_reintenta_y_lo_dice()
    {
        Respond(() => throw new TaskCanceledException("timeout"));

        var result = await CreateEnabledService().SendAsync("boom");

        Assert.False(result.Success);
        Assert.Null(result.StatusCode);
        Assert.StartsWith("Timeout", result.Detail);
        Assert.Equal(2, _handler.RequestCount);
    }

    // DNS o conexión rechazada: error de red, sin reintento.
    [Fact]
    public async Task Entrega_con_error_de_DNS_falla_sin_reintento()
    {
        Respond(() => throw new HttpRequestException("No such host is known. (hooks.example:443)"));

        var result = await CreateEnabledService().SendAsync("boom");

        Assert.False(result.Success);
        Assert.StartsWith("Network error:", result.Detail);
        Assert.Equal(1, _handler.RequestCount);
        Assert.False(ReadStatus()!.LastSucceeded);
    }

    // El activity log solo marca los cambios de estado, no cada alerta perdida.
    [Fact]
    public async Task Entrega_registra_solo_las_transiciones_de_fallo_y_recuperacion()
    {
        var service = CreateEnabledService();
        Respond(() => new HttpResponseMessage(HttpStatusCode.BadRequest));
        await service.SendAsync("uno");
        await service.SendAsync("dos");
        Respond(() => new HttpResponseMessage(HttpStatusCode.OK));
        await service.SendAsync("tres");
        await service.SendAsync("cuatro");

        Assert.Equal(["alert.delivery.failed", "alert.delivery.recovered"], _activity.Entries.Select(e => e.Action));
        var failed = _activity.Entries[0];
        Assert.Equal("error", failed.Level);
        Assert.Contains("hooks.example", failed.Message);
        Assert.DoesNotContain("SECRETO123", failed.Message);
        var status = ReadStatus()!;
        Assert.True(status.LastSucceeded);
        Assert.NotNull(status.LastFailureAt);
        Assert.Equal(status.LastAttemptAt, status.LastSuccessAt);
    }

    // Lo que hay en el disco lo pudo escribir otro proceso (un worker): la transición se mide contra él.
    [Fact]
    public async Task Entrega_detecta_la_recuperacion_de_un_fallo_que_registro_otro_proceso()
    {
        new AlertDeliveryStatusStore(Options.Create(new AppOptions { DataDir = _dataDir }))
            .Record("pipeline.failure", new AlertDeliveryResult(false, "HTTP 503", 503), DateTimeOffset.UtcNow.AddMinutes(-5));

        await CreateEnabledService().SendAsync("vuelve");

        Assert.Equal(["alert.delivery.recovered"], _activity.Entries.Select(e => e.Action));
    }

    [Fact]
    public async Task Sin_webhook_la_alerta_cuenta_como_atendida_y_no_toca_el_estado()
    {
        var result = await CreateService().SendAsync("solo log");

        Assert.Same(AlertDeliveryResult.NotConfigured, result);
        Assert.Equal(0, _handler.RequestCount);
        Assert.Null(ReadStatus());
    }

    // Un apagado o un job cancelado no dice nada del webhook.
    [Fact]
    public async Task Entrega_cancelada_por_quien_llama_no_registra_estado()
    {
        using var cts = new CancellationTokenSource();
        Respond(() =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        });

        var result = await CreateEnabledService().SendAsync("boom", cts.Token);

        Assert.False(result.Success);
        Assert.Equal(1, _handler.RequestCount);
        Assert.Null(ReadStatus());
        Assert.Empty(_activity.Entries);
    }

    // Con settings.json ilegible el webhook de Ajustes no se puede leer: se usa el de ALERT_WEBHOOK_URL
    // y se avisa; sin él la alerta solo queda en el log, y se dice como error.
    [Theory]
    [InlineData("https://env.example/hook", 1, LogLevel.Warning)]
    [InlineData(null, 0, LogLevel.Error)]
    public async Task Settings_ilegible_avisa_y_usa_solo_el_webhook_del_entorno(string? envWebhook, int expectedPosts, LogLevel expectedLevel)
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{ no es json");
        var logger = new CapturingLogger();
        var service = CreateService(new AppOptions { AlertWebhookUrl = envWebhook }, logger: logger);

        await service.SendAsync("boom");

        Assert.Equal(expectedPosts, _handler.RequestCount);
        Assert.Contains(logger.Entries, e => e.Level == expectedLevel && e.Message.Contains("settings.json"));
    }

    [Fact]
    public async Task SendPipelineFailureAsync_lleva_el_status_del_aviso()
    {
        var service = CreateEnabledService();

        await service.SendPipelineFailureAsync(new PipelineFailureAlert { PipelineId = "p", JobId = "j", JobType = "Incremental", Stage = "sql", Message = "m" });
        Assert.Equal("error", JsonDocument.Parse(_handler.LastBody!).RootElement.GetProperty("status").GetString());

        await service.SendPipelineFailureAsync(new PipelineFailureAlert { PipelineId = "p", JobId = "j", JobType = "Incremental", Stage = "sql", Message = "m", Status = PipelineFailureAlert.Warning });
        Assert.Equal("warning", JsonDocument.Parse(_handler.LastBody!).RootElement.GetProperty("status").GetString());
    }

    // Una prueba manual desde Ajustes no debe tapar una caída real.
    [Fact]
    public async Task SendTestAlertAsync_no_toca_el_estado_de_entrega()
    {
        await CreateService().SendTestAlertAsync("https://logic.example/test");

        Assert.Null(ReadStatus());
    }

    // La URL del webhook lleva la firma (sig=...) en la query: es un secreto y no debe acabar
    // en los logs; basta con el host para diagnosticar.
    [Fact]
    public async Task WebhookFallido_RegistraElHostPeroNoLaFirma()
    {
        _handler.ResponseFactory = () => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var logger = new CapturingLogger();
        var service = CreateService(
            settings: new AppSettings { AlertEnabled = true, AlertWebhookUrl = "https://hooks.example/run?sig=SECRETO123" },
            logger: logger);

        await service.SendAsync("boom");

        Assert.Contains(logger.Messages, m => m.Contains("hooks.example"));
        Assert.DoesNotContain(logger.Messages, m => m.Contains("SECRETO123"));
    }

    // Con la app real (DI y logging reales) el POST pasa por IHttpClientFactory, cuyos loggers escriben
    // la URL de cada petición. Redactan la query (sig=), pero no la ruta, donde otros webhooks (Slack,
    // Teams, Discord) llevan el token: ninguno de los dos debe salir en ningún log.
    [Fact]
    public async Task Los_secretos_de_la_URL_no_salen_en_ningun_log_de_la_app()
    {
        var handler = new TestHttpHandler();
        await using var factory = new AlertLogFactory(handler);
        var service = factory.Services.GetRequiredService<AlertService>();

        var result = await service.SendAsync("boom");

        // 200 del stub: el POST salió de verdad (sin webhook, SendAsync también da Success).
        Assert.Equal(200, result.StatusCode);
        Assert.DoesNotContain(factory.Logs.Messages, m => m.Contains("PATHTOKEN123"));
        Assert.DoesNotContain(factory.Logs.Messages, m => m.Contains("SECRETO123"));
    }

    private sealed class AlertLogFactory(TestHttpHandler handler) : ApiWebApplicationFactory
    {
        public CapturingLoggerProvider Logs { get; } = new();

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings)
            {
                ["ALERT_WEBHOOK_URL"] = "https://hooks.example/services/PATHTOKEN123/run?sig=SECRETO123",
            };

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<ILoggerProvider>(Logs);
            services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => handler));
        }
    }

    // El "enviar prueba" de Settings postea a la URL escrita a mano: solo https.
    [Theory]
    [InlineData("http://10.0.0.5/admin")]
    [InlineData("file:///etc/passwd")]
    [InlineData("no-es-una-url")]
    public async Task SendTestAlertAsync_SinHttps_NoPostea(string url)
    {
        var result = await CreateService().SendTestAlertAsync(url);

        Assert.False(result.Success);
        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task SendTestAlertAsync_RecortaElCuerpoDeLaRespuesta()
    {
        _handler.ResponseFactory = () => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(new string('x', 5000)),
        };

        var result = await CreateService().SendTestAlertAsync("https://logic.example/test");

        Assert.False(result.Success);
        Assert.True(result.Detail!.Length < 400, $"Detail de {result.Detail.Length} caracteres");
    }

    private sealed class CapturingLogger : ILogger<AlertService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IEnumerable<string> Messages => Entries.Select(e => e.Message);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task SendPipelineFailureAsync_WhenDisabledAndNoEnv_DoesNotPost()
    {
        var service = CreateService();

        await service.SendPipelineFailureAsync(new PipelineFailureAlert
        {
            PipelineId = "p1",
            JobId = "j1",
            JobType = "Incremental",
            Stage = "ingest",
            Message = "boom",
        });

        Assert.Equal(0, _handler.RequestCount);
    }

    [Fact]
    public async Task SendPipelineFailureAsync_WhenEnabled_PostsStructuredPayload()
    {
        _handler.ResponseFactory = () => new HttpResponseMessage(HttpStatusCode.OK);
        var service = CreateService(settings: new AppSettings
        {
            AlertEnabled = true,
            AlertWebhookUrl = "https://logic.example/webhook",
        });

        await service.SendPipelineFailureAsync(new PipelineFailureAlert
        {
            PipelineId = "pipe-1",
            PipelineName = "Sales",
            JobId = "job-1",
            JobType = "Incremental",
            Stage = "sql",
            Message = "merge failed",
        });

        Assert.Equal(1, _handler.RequestCount);
        var body = _handler.LastBody;
        Assert.NotNull(body);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("pipeline.failure", doc.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("pipe-1", doc.RootElement.GetProperty("pipelineId").GetString());
        Assert.Equal("job-1", doc.RootElement.GetProperty("jobId").GetString());
        Assert.Equal("sql", doc.RootElement.GetProperty("stage").GetString());
        Assert.Equal("merge failed", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task SendPipelineFailureAsync_FallsBackToEnvWebhook()
    {
        _handler.ResponseFactory = () => new HttpResponseMessage(HttpStatusCode.Accepted);
        var service = CreateService(new AppOptions { AlertWebhookUrl = "https://env.example/hook" });

        await service.SendPipelineFailureAsync(new PipelineFailureAlert
        {
            PipelineId = "p1",
            JobId = "j1",
            JobType = "Full",
            Stage = "ingest",
            Message = "err",
        });

        Assert.Equal(1, _handler.RequestCount);
        Assert.Equal("https://env.example/hook", _handler.LastUrl);
    }

    [Fact]
    public async Task SendTestAlertAsync_ReturnsSuccessOnOk()
    {
        _handler.ResponseFactory = () => new HttpResponseMessage(HttpStatusCode.OK);
        var service = CreateService();

        var result = await service.SendTestAlertAsync("https://logic.example/test");

        Assert.True(result.Success);
        Assert.Equal(200, result.StatusCode);
        using var doc = JsonDocument.Parse(_handler.LastBody!);
        Assert.Equal("test.ping", doc.RootElement.GetProperty("eventType").GetString());
    }

    // Contrato con la Logic App de correo: tablas accionables y estado de la corrección automática.
    [Theory]
    [InlineData(true, false, true, "scheduled")]
    [InlineData(true, false, false, "failed")]
    [InlineData(true, false, null, "off")]
    [InlineData(false, true, true, "unresolved")]
    [InlineData(false, false, true, "none")]
    public async Task AlertaDeConciliacion_LlevaLasTablasYElEstadoDeLaCorreccion(bool eligible, bool attempted, bool? launched, string expected)
    {
        var service = CreateService(settings: new AppSettings
        {
            AlertEnabled = true,
            AlertWebhookUrl = "https://hooks.example/run",
            AutoRemediate = true,
        });

        await service.SendReconcileAlertAsync(new ReconcileAlert
        {
            EventType = ReconcileAlert.Values,
            PipelineId = "pipe-1",
            PipelineName = "Lean",
            JobId = "job-1",
            Message = "diferencias",
            Entities = ["custtable", "vendtable"],
            AutoFixEligible = eligible,
            AutoFixAttempted = attempted,
            AutoFixLaunched = launched,
        });

        using var doc = JsonDocument.Parse(_handler.LastBody!);
        var root = doc.RootElement;
        Assert.Equal("reconcile.values", root.GetProperty("eventType").GetString());
        Assert.Equal(["custtable", "vendtable"], root.GetProperty("entities").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(expected, root.GetProperty("autoRemediation").GetString());
        Assert.Equal("diferencias", root.GetProperty("text").GetString());
    }

    private sealed class TestHttpHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public string? LastUrl { get; private set; }
        public string? LastBody { get; private set; }
        public Func<HttpResponseMessage>? ResponseFactory { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastUrl = request.RequestUri?.ToString();
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return ResponseFactory?.Invoke() ?? new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    private sealed class TestHttpClientFactory(TestHttpHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}