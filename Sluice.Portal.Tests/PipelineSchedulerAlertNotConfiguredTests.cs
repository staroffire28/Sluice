using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// F5: sin webhook configurado la alerta solo va al log y no cuenta como entregada: si después se
// configura el webhook, el aviso pendiente del episodio llega.
public sealed partial class PipelineSchedulerServiceTests
{
    [Fact]
    public async Task Poll_alerta_sin_webhook_no_consume_el_episodio()
    {
        var noWebhook = Options.Create(new AppOptions { DataDir = _dataDir });
        _pipelines.Add("pipe-lag", enabled: true);
        _catalog.Set("pipe-lag", LagCatalog(closedHoursAgo: 10));
        var service = CreateService(noWebhook);

        await PollAsync(service);
        Assert.Empty(_webhook.Bodies);

        new SettingsStore(noWebhook).Save(new AppSettings { AlertEnabled = true, AlertWebhookUrl = Webhook });
        await PollAsync(service);

        Assert.Contains("pipe-lag atrasado", Assert.Single(_webhook.Bodies));
        Assert.Single(_activity.Entries, e => e.Action == "pipeline.lag");
    }
}
