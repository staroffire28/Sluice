using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Components.Shared;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F2 (paso 1): con el webhook caído las alertas de un solo disparo se pierden y solo Ajustes lo
// decía. La entrega "está fallando" si hay un webhook configurado ahora y la última entrega real
// falló; eso lo leen el Panel y /health. Una prueba correcta al webhook configurado cuenta como
// recuperación, para poder comprobar el arreglo sin esperar a la siguiente alerta real.
public sealed class AlertDeliveryFailingTests : IDisposable
{
    private const string Hook = "https://hooks.example/services/PATHTOKEN123/run?sig=SECRETO123";
    private const string RemoteDetail = "HTTP 500: respuesta-del-servidor-remoto";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-alert-failing-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingWebhookHandler _webhook = new();
    private readonly RecordingActivityLog _activity = new();

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private AlertDeliveryStatusStore StatusStore() =>
        new(Options.Create(new AppOptions { DataDir = _dataDir }));

    private AlertService CreateService(AppSettings? settings = null, string? envWebhook = null)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = envWebhook });
        var store = new SettingsStore(options);
        if (settings is not null)
        {
            store.Save(settings);
        }

        return new AlertService(options, store, NullLogger<AlertService>.Instance,
            new RecordingHttpClientFactory(_webhook), StatusStore(), _activity)
        {
            RetryDelay = TimeSpan.Zero,
        };
    }

    private AlertService CreateEnabledService() =>
        CreateService(new AppSettings { AlertEnabled = true, AlertWebhookUrl = Hook });

    private void SeedFailure(int times = 1)
    {
        var store = StatusStore();
        for (var i = 0; i < times; i++)
        {
            store.Record("pipeline.failure", new AlertDeliveryResult(false, RemoteDetail, 500), DateTimeOffset.UtcNow.AddMinutes(-10 + i));
        }
    }

    [Fact]
    public async Task Falla_con_webhook_configurado_y_cuenta_los_intentos()
    {
        var service = CreateEnabledService();
        _webhook.StatusCode = HttpStatusCode.BadRequest;

        await service.SendAsync("uno");
        await service.SendAsync("dos");

        var failing = service.FailingDelivery();
        Assert.NotNull(failing);
        Assert.Equal(2, failing.FailedSinceLastSuccess);
        Assert.NotNull(failing.LastFailureAt);
    }

    // "Desde cuándo" es el primer fallo de la racha, aunque sigan fallando más entregas.
    [Fact]
    public void La_racha_conserva_la_fecha_del_primer_fallo_y_un_acierto_la_borra()
    {
        var store = StatusStore();
        var first = new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero);
        store.Record("pipeline.failure", new AlertDeliveryResult(false, RemoteDetail, 500), first);
        store.Record("pipeline.failure", new AlertDeliveryResult(false, RemoteDetail, 500), first.AddHours(1));
        store.Record("system.alert", new AlertDeliveryResult(false, RemoteDetail, 500), first.AddHours(2));

        var failing = store.Get()!;
        Assert.Equal(first, failing.FailingSince);
        Assert.Equal(first.AddHours(2), failing.LastFailureAt);
        Assert.Equal(3, failing.FailedSinceLastSuccess);

        store.Record("system.alert", new AlertDeliveryResult(true, "HTTP 200", 200), first.AddHours(3));
        Assert.Null(store.Get()!.FailingSince);

        store.Record("system.alert", new AlertDeliveryResult(false, RemoteDetail, 500), first.AddHours(4));
        Assert.Equal(first.AddHours(4), store.Get()!.FailingSince);
    }

    // Un status.json de una versión anterior (o de un worker sin actualizar) no trae failingSince: se
    // lee igual, y la racha que sigue se fija en el último fallo que tenía guardado.
    [Fact]
    public void Un_estado_sin_el_campo_cae_al_ultimo_fallo()
    {
        var path = Path.Combine(_dataDir, "alerts", "status.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """
            {"lastAttemptAt":"2026-11-20T08:00:00+00:00","lastSucceeded":false,"lastEventType":"pipeline.failure",
             "lastFailureAt":"2026-11-20T08:00:00+00:00","failedSinceLastSuccess":2}
            """);
        var store = StatusStore();

        var legacy = CreateEnabledService().FailingDelivery();
        Assert.NotNull(legacy);
        Assert.Null(legacy.FailingSince);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero), legacy.LastFailureAt);

        store.Record("pipeline.failure", new AlertDeliveryResult(false, RemoteDetail, 500), DateTimeOffset.UtcNow);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 8, 0, 0, TimeSpan.Zero), store.Get()!.FailingSince);
    }

    [Fact]
    public void Falla_con_el_webhook_de_ALERT_WEBHOOK_URL()
    {
        SeedFailure();

        Assert.NotNull(CreateService(envWebhook: Hook).FailingDelivery());
    }

    // Un estado viejo de un webhook que ya se quitó no deja el portal avisando para siempre.
    [Fact]
    public void El_mismo_fallo_sin_webhook_configurado_no_avisa()
    {
        SeedFailure();

        Assert.Null(CreateService().FailingDelivery());
        Assert.Null(CreateService(new AppSettings { AlertEnabled = false, AlertWebhookUrl = Hook }).FailingDelivery());
    }

    [Fact]
    public void Sin_estado_no_avisa()
    {
        Assert.Null(CreateEnabledService().FailingDelivery());
    }

    [Fact]
    public void Con_el_estado_ilegible_no_avisa()
    {
        var path = Path.Combine(_dataDir, "alerts", "status.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ no es json");

        Assert.Null(CreateEnabledService().FailingDelivery());
    }

    [Fact]
    public async Task Tras_una_entrega_correcta_no_avisa()
    {
        var service = CreateEnabledService();
        SeedFailure(3);
        Assert.NotNull(service.FailingDelivery());

        await service.SendAsync("vuelve");

        Assert.Null(service.FailingDelivery());
    }

    [Fact]
    public async Task Prueba_correcta_tras_un_fallo_registra_la_recuperacion_una_vez()
    {
        var service = CreateEnabledService();
        SeedFailure(2);

        var result = await service.SendTestAlertAsync(null);

        Assert.True(result.Success);
        Assert.Null(service.FailingDelivery());
        var status = StatusStore().Get()!;
        Assert.True(status.LastSucceeded);
        Assert.Equal(0, status.FailedSinceLastSuccess);
        var recovered = Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.recovered");
        Assert.Contains("2", recovered.Message);
        Assert.DoesNotContain(_activity.Entries, e => e.Action == "alert.delivery.failed");

        // Una segunda prueba correcta ya no es una transición.
        await service.SendTestAlertAsync(Hook);
        Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.recovered");
    }

    // La URL escrita en Ajustes (o la guardada) es la que reciben las alertas: se compara tal cual.
    [Fact]
    public async Task Prueba_correcta_a_la_url_configurada_escrita_a_mano_tambien_recupera()
    {
        var service = CreateEnabledService();
        SeedFailure();

        await service.SendTestAlertAsync("  " + Hook + " ");

        Assert.Null(service.FailingDelivery());
    }

    [Fact]
    public async Task Prueba_fallida_no_cambia_el_estado_ni_el_recuento()
    {
        var service = CreateEnabledService();
        SeedFailure(2);
        var before = StatusStore().Get()!;
        _webhook.StatusCode = HttpStatusCode.BadRequest;

        var result = await service.SendTestAlertAsync(Hook);

        Assert.False(result.Success);
        Assert.Equal(before, StatusStore().Get());
        Assert.Empty(_activity.Entries);
    }

    [Fact]
    public async Task Prueba_correcta_sin_fallo_previo_no_cambia_el_estado()
    {
        var service = CreateEnabledService();
        StatusStore().Record("pipeline.failure", new AlertDeliveryResult(true, "HTTP 200", 200), DateTimeOffset.UtcNow.AddHours(-1));
        var before = StatusStore().Get()!;

        await service.SendTestAlertAsync(Hook);

        Assert.Equal(before, StatusStore().Get());
        Assert.Empty(_activity.Entries);
    }

    // Una prueba a otra URL (escrita y sin guardar) no dice nada del webhook al que van las alertas.
    [Fact]
    public async Task Prueba_correcta_a_otra_url_no_tapa_el_fallo()
    {
        var service = CreateEnabledService();
        SeedFailure();
        var before = StatusStore().Get()!;

        var result = await service.SendTestAlertAsync("https://otro.example/hook");

        Assert.True(result.Success);
        Assert.NotNull(service.FailingDelivery());
        Assert.Equal(before, StatusStore().Get());
        Assert.Empty(_activity.Entries);
    }

    // /health (orquestador): alerts = ok | failing, degraded mientras falle y siempre 200.
    private sealed class Factory(string? webhook) : ApiWebApplicationFactory
    {
        public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "sluice-health-alerts", Guid.NewGuid().ToString("N"));

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings) { ["DATA_DIR"] = DataDir, ["ALERT_WEBHOOK_URL"] = webhook };

        public void SeedStatus(bool succeeded) =>
            new AlertDeliveryStatusStore(Options.Create(new AppOptions { DataDir = DataDir }))
                .Record("pipeline.failure", new AlertDeliveryResult(succeeded, succeeded ? "HTTP 200" : RemoteDetail, succeeded ? 200 : 500), DateTimeOffset.UtcNow);
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetHealthAsync(Factory factory)
    {
        var response = await factory.CreateClient().GetAsync("/health");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Health_entrega_fallando_devuelve_degraded_con_200_sin_la_url_ni_el_detalle()
    {
        using var factory = new Factory(Hook);
        factory.SeedStatus(succeeded: false);

        var (status, body) = await GetHealthAsync(factory);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("degraded", json.GetProperty("status").GetString());
        Assert.Equal("failing", json.GetProperty("alerts").GetString());
        Assert.Equal("ok", json.GetProperty("scheduler").GetString());
        Assert.DoesNotContain("hooks.example", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PATHTOKEN123", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRETO123", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("respuesta-del-servidor-remoto", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Common.Health.Reason.AlertsFailing"], HealthPill.DegradedReasons(body));
    }

    [Theory]
    [InlineData(true, true)]   // webhook configurado, última entrega correcta
    [InlineData(true, null)]   // webhook configurado, nada enviado aún
    [InlineData(false, false)] // fallo de un webhook que ya no está configurado
    public async Task Health_sin_entrega_fallando_alerts_ok(bool configured, bool? succeeded)
    {
        using var factory = new Factory(configured ? Hook : null);
        if (succeeded is { } ok)
        {
            factory.SeedStatus(ok);
        }

        var (status, body) = await GetHealthAsync(factory);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("alerts").GetString());
    }
}
