using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F6: con el webhook caído las alertas de un solo disparo se pierden. El estado de entrega cuenta
// cuántas no llegaron desde la última que sí, y el aviso de recuperación lo dice.
public sealed class AlertLostCountTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-alert-lost-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingWebhookHandler _webhook = new();
    private readonly RecordingActivityLog _activity = new();

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Recuperacion_cita_las_alertas_que_no_llegaron_y_reinicia_el_recuento()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = "https://hooks.example/run" });
        var status = new AlertDeliveryStatusStore(options);
        var service = new AlertService(options, new SettingsStore(options), NullLogger<AlertService>.Instance,
            new RecordingHttpClientFactory(_webhook), status, _activity)
        {
            RetryDelay = TimeSpan.Zero,
        };

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await service.SendAsync("uno");
        await service.SendAsync("dos");
        await service.SendAsync("tres");
        Assert.Equal(3, status.Get()!.FailedSinceLastSuccess);

        _webhook.StatusCode = HttpStatusCode.OK;
        await service.SendAsync("cuatro");

        Assert.Equal(0, status.Get()!.FailedSinceLastSuccess);
        var recovered = Assert.Single(_activity.Entries, e => e.Action == "alert.delivery.recovered");
        Assert.Contains("3", recovered.Message);
    }
}
