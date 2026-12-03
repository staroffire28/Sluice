using System.Net.Http.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;

namespace Sluice.Portal.UITests;

// I5: con la retención de origen borrando de verdad, el diálogo de reset avisa de que la historia
// anterior al lago solo queda en el parquet que se va a borrar, y no deja confirmar sin marcarlo.
[Collection("blazor-ui")]
public sealed class ResetHistoryWarningTests
{
    private readonly BlazorAppFixture _fx;

    public ResetHistoryWarningTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Reset_dialog_warns_about_lost_history_and_needs_acknowledgement()
    {
        var path = Path.Combine(_fx.DataDir, "settings.json");
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        try
        {
            await File.WriteAllTextAsync(path, "{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": false}");

            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await page.GetByTestId($"actions-{BlazorAppFixture.PipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
            await page.GetByTestId($"reset-{BlazorAppFixture.PipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            await Assertions.Expect(page.GetByText("only exists in the parquet").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            var confirm = page.GetByTestId("pipe-reset-confirm");
            // fluent-button pone disabled en el host: se mira el atributo, no ToBeDisabledAsync.
            await Assertions.Expect(confirm).ToHaveAttributeAsync("disabled", "", new LocatorAssertionsToHaveAttributeOptions { Timeout = 10000 });

            await page.GetByTestId("pipe-reset-ack").ClickAsync();

            await Assertions.Expect(confirm).Not.ToHaveAttributeAsync("disabled", "", new LocatorAssertionsToHaveAttributeOptions { Timeout = 10000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            if (original is null)
            {
                File.Delete(path);
            }
            else
            {
                await File.WriteAllTextAsync(path, original);
            }
        }
    }

    // D4: el servicio rechaza el reset con la historia en riesgo si no llega el acuse; la página le
    // pasa el de su casilla, así que marcarla y confirmar resetea. Pipeline propio con el parquet en
    // el disco del portal (nada que borrar, ningún almacén remoto) para no tocar los del fixture.
    [Fact]
    public async Task Reset_dialog_passes_the_acknowledgement_and_resets()
    {
        const string pipelineId = "pipe-reset-ack-ui";
        var handler = new HttpClientHandler { CookieContainer = new System.Net.CookieContainer(), UseCookies = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri(_fx.BaseUrl), Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.Add("X-Sluice-Client", "ui-tests");
        (await http.PostAsJsonAsync("/auth/login", new { Key = BlazorAppFixture.UiKey })).EnsureSuccessStatusCode();
        (await http.PostAsJsonAsync("/api/pipelines", new Pipeline
        {
            Id = pipelineId,
            Name = "Reset Ack Pipeline",
            SourceId = BlazorAppFixture.PortalSourceId,
            DestinationId = "conn-dst-ui",
            Enabled = false,
        })).EnsureSuccessStatusCode();

        var path = Path.Combine(_fx.DataDir, "settings.json");
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        try
        {
            await File.WriteAllTextAsync(path, "{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": false}");

            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await page.GetByTestId($"actions-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
            await page.GetByTestId($"reset-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            var confirm = page.GetByTestId("pipe-reset-confirm");
            await page.GetByTestId("pipe-reset-ack").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await Assertions.Expect(confirm).Not.ToHaveAttributeAsync("disabled", "", new LocatorAssertionsToHaveAttributeOptions { Timeout = 15000 });
            await confirm.ClickAsync();

            await Assertions.Expect(page.GetByText("Pipeline reset:").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            if (original is null)
            {
                File.Delete(path);
            }
            else
            {
                await File.WriteAllTextAsync(path, original);
            }

            await http.DeleteAsync($"/api/pipelines/{pipelineId}");
        }
    }

    [Fact]
    public async Task Reset_dialog_without_purging_retention_needs_no_acknowledgement()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoInteractiveAsync("/pipelines");
        await page.GetByTestId($"actions-{BlazorAppFixture.PipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await page.GetByTestId($"reset-{BlazorAppFixture.PipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });

        var confirm = page.GetByTestId("pipe-reset-confirm");
        await confirm.WaitForAsync(new LocatorWaitForOptions { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId("pipe-reset-ack")).ToHaveCountAsync(0);
        Assert.Null(await confirm.GetAttributeAsync("disabled"));
        await page.AssertNoBlazorErrorsAsync();
    }
}
