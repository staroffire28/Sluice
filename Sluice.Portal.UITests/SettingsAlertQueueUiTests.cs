using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.UITests;

// Podía haber alertas esperando reenvío sin que nada lo mostrara: el Panel solo lo dice mientras la
// última entrega falla (no tras recuperarse el webhook, ni con un 4xx repetido, ni sin webhook).
// Ajustes → Alertas → Última entrega dice cuántas hay en cola; con la cola vacía no pinta nada.
[Collection("blazor-ui")]
public sealed class SettingsAlertQueueUiTests
{
    private readonly BlazorAppFixture _fx;

    public SettingsAlertQueueUiTests(BlazorAppFixture fx) => _fx = fx;

    private string OutboxDir => Path.Combine(_fx.DataDir, "alerts", "outbox");

    [Fact]
    // Sin webhook configurado (el estado del fixture): el scheduler no reenvía nada, así que las
    // sembradas siguen en la cola, y el Panel no avisa de ellas.
    public async Task Settings_shows_how_many_alerts_wait_in_the_queue()
    {
        try
        {
            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(1366, 768);

            // (a) Cola vacía: el bloque de la última entrega está, sin la línea de la cola.
            await page.GotoInteractiveAsync("/settings");
            await page.GetByTestId("settings-alert-delivery").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
            var queued = page.GetByTestId("settings-alert-queued");
            await Assertions.Expect(queued).ToHaveCountAsync(0);

            // (b) Dos alertas en la cola.
            var outbox = new AlertOutboxStore(Options.Create(new AppOptions { DataDir = _fx.DataDir }));
            for (var i = 0; i < 2; i++)
            {
                outbox.Enqueue("pipeline.failure", new System.Text.Json.Nodes.JsonObject { ["eventType"] = "pipeline.failure", ["message"] = $"uitest {i}" });
            }

            await page.GotoInteractiveAsync("/settings");

            await Assertions.Expect(queued).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
            await Assertions.Expect(page.GetByTestId("settings-alert-delivery").GetByTestId("settings-alert-queued")).ToHaveCountAsync(1);
            // Al menos las 2 sembradas (una alerta del scheduler en esta ventana podría sumar alguna).
            await Assertions.Expect(queued).ToContainTextAsync(new System.Text.RegularExpressions.Regex(@"\b([2-9]|\d{2,}) alert\(s\) waiting to be resent to the webhook"));
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            if (Directory.Exists(OutboxDir))
            {
                Directory.Delete(OutboxDir, recursive: true);
            }
        }
    }
}
