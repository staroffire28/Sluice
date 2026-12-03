using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Playwright;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.UITests;

// F2 (paso 1): con el webhook caído las alertas de un solo disparo se perdían y solo Ajustes lo
// decía. El Panel avisa mientras la última entrega al webhook configurado haya fallado, con los
// intentos fallidos y un enlace a Ajustes; sin fallo no pinta nada. Paso 2: las de un solo disparo se
// guardan y se reintentan durante 24 h, y el aviso dice cuántas hay en cola.
[Collection("blazor-ui")]
public sealed class DashboardAlertDeliveryUiTests
{
    // Puerto 9 (discard) en loopback: si el scheduler llegara a enviar algo, se rechaza al momento.
    private const string Hook = "https://127.0.0.1:9/sluice-uitest-hook";

    private readonly BlazorAppFixture _fx;

    public DashboardAlertDeliveryUiTests(BlazorAppFixture fx) => _fx = fx;

    private string SettingsPath => Path.Combine(_fx.DataDir, "settings.json");
    private string StatusPath => Path.Combine(_fx.DataDir, "alerts", "status.json");
    private string OutboxDir => Path.Combine(_fx.DataDir, "alerts", "outbox");

    private void SeedStatus(bool succeeded, int times = 1)
    {
        var store = new AlertDeliveryStatusStore(Options.Create(new AppOptions { DataDir = _fx.DataDir }));
        for (var i = 0; i < times; i++)
        {
            store.Record("pipeline.failure",
                new AlertDeliveryResult(succeeded, succeeded ? "HTTP 200" : "HTTP 500: respuesta-del-servidor-remoto", succeeded ? 200 : 500),
                DateTimeOffset.UtcNow);
        }
    }

    [Fact]
    // Ninguna fase depende de que el scheduler no entregue nada al webhook sembrado: un sondeo solo
    // podría sumar fallos (el recuento se comprueba como mínimo). "Entrega correcta → sin aviso" lo
    // cubren los unitarios.
    public async Task Dashboard_warns_while_alert_delivery_fails_and_not_without_a_configured_webhook()
    {
        var originalSettings = File.Exists(SettingsPath) ? await File.ReadAllTextAsync(SettingsPath) : null;
        var originalStatus = File.Exists(StatusPath) ? await File.ReadAllTextAsync(StatusPath) : null;
        try
        {
            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(1366, 768);

            // (a) Estado inicial del fixture, sin webhook configurado: no hay aviso.
            await page.GotoInteractiveAsync("/");
            await page.GetByTestId("dashboard-queue").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
            var warning = page.GetByTestId("dashboard-alert-delivery-failing");
            await Assertions.Expect(warning).ToHaveCountAsync(0);

            // (b) Webhook configurado y 3 entregas fallidas: aviso con el recuento y el enlace a Ajustes.
            await File.WriteAllTextAsync(SettingsPath,
                JsonSerializer.Serialize(new AppSettings { AlertEnabled = true, AlertWebhookUrl = Hook }, JsonDefaults.Options));
            SeedStatus(succeeded: false, times: 3);
            var outbox = new AlertOutboxStore(Options.Create(new AppOptions { DataDir = _fx.DataDir }));
            for (var i = 0; i < 2; i++)
            {
                outbox.Enqueue("pipeline.failure", new System.Text.Json.Nodes.JsonObject { ["eventType"] = "pipeline.failure", ["message"] = $"uitest {i}" });
            }

            await page.GotoInteractiveAsync("/");

            await Assertions.Expect(warning).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
            await Assertions.Expect(warning).ToContainTextAsync("have not reached the webhook since");
            // Al menos los 3 sembrados (un sondeo del scheduler podría sumar alguno).
            await Assertions.Expect(warning).ToContainTextAsync(new System.Text.RegularExpressions.Regex(@"\b([3-9]|\d{2,}) failed delivery attempt"));
            // Al menos las 2 sembradas (una alerta del scheduler en esta ventana podría sumar alguna).
            await Assertions.Expect(warning).ToContainTextAsync(new System.Text.RegularExpressions.Regex(@"are kept and retried for 24 h; ([2-9]|\d{2,}) queued now"));
            await Assertions.Expect(warning).Not.ToContainTextAsync("respuesta-del-servidor-remoto");
            await Assertions.Expect(warning).Not.ToContainTextAsync("127.0.0.1");
            await Assertions.Expect(warning.Locator("a[href='/settings']")).ToHaveCountAsync(1);

            // (c) Sin webhook configurado otra vez, con el estado aún fallido: el aviso desaparece.
            await RestoreSettingsAsync(originalSettings);
            await page.GotoInteractiveAsync("/");
            await page.GetByTestId("dashboard-queue").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });

            await Assertions.Expect(warning).ToHaveCountAsync(0);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            // Primero sin webhook: los demás tests no deben heredar un portal con alertas fallando.
            await RestoreSettingsAsync(originalSettings);

            if (Directory.Exists(OutboxDir))
            {
                Directory.Delete(OutboxDir, recursive: true);
            }

            if (originalStatus is null)
            {
                if (File.Exists(StatusPath))
                {
                    File.Delete(StatusPath);
                }
            }
            else
            {
                await File.WriteAllTextAsync(StatusPath, originalStatus);
            }
        }
    }

    private async Task RestoreSettingsAsync(string? original)
    {
        if (original is null)
        {
            File.Delete(SettingsPath);
        }
        else
        {
            await File.WriteAllTextAsync(SettingsPath, original);
        }
    }
}
