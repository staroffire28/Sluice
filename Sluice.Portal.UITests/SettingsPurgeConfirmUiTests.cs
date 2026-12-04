using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.UITests;

// U4: un guardado de Ajustes que hace que la retención de snapshots del origen pase a borrar de verdad
// (desactivar la simulación con la retención activa, o activar la retención con la simulación ya
// desactivada) abre un diálogo que exige marcar un acuse; cancelar no guarda nada. El resto de
// guardados (volver a la simulación, cambiar otro campo) siguen siendo directos.
[Collection("blazor-ui")]
public sealed class SettingsPurgeConfirmUiTests
{
    private readonly BlazorAppFixture _fx;

    public SettingsPurgeConfirmUiTests(BlazorAppFixture fx) => _fx = fx;

    private string SettingsPath => Path.Combine(_fx.DataDir, "settings.json");

    [Theory]
    [InlineData("es", "más de 30 días", "Cancelar", "Activar el borrado")]
    [InlineData("en", "older than 30 days", "Cancel", "Turn on deletion")]
    public async Task Disabling_dry_run_with_retention_on_asks_for_acknowledgement(string culture, string warningText, string cancel, string confirm)
    {
        await WithSettingsAsync(new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = true }, async seeded =>
        {
            var page = await OpenSettingsAsync(culture, 1366, 768);

            await page.GetByTestId("settings-source-dry-run").ClickAsync(new() { Timeout = 15000 });
            await page.GetByTestId("settings-save").ClickAsync();

            var warning = page.GetByTestId("settings-purge-warning");
            await Assertions.Expect(warning).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(warning).ToContainTextAsync(warningText);
            await Assertions.Expect(page.DialogButton(cancel)).ToBeVisibleAsync();
            await Assertions.Expect(page.DialogButton(confirm)).ToBeVisibleAsync();
            // fluent-button pone disabled en el host: se mira el atributo, no ToBeDisabledAsync.
            await Assertions.Expect(page.GetByTestId("settings-purge-confirm")).ToHaveAttributeAsync("disabled", "");
            await AssertDialogFitsAsync(page);
            // El diálogo modal se lleva el foco: no se queda en el botón Guardar de la página.
            Assert.True(await page.EvaluateAsync<bool>("() => !!document.activeElement?.closest('fluent-dialog')"), "El foco no está en el diálogo.");
            Assert.Equal(seeded, await File.ReadAllTextAsync(SettingsPath));
            await Assertions.Expect(page.GetByTestId("settings-saved")).ToHaveCountAsync(0);

            // Cancelar no guarda y deja el formulario como estaba: volver a guardar abre el diálogo
            // otra vez, con el acuse sin marcar.
            await page.DialogButton(cancel).ClickAsync();
            await Assertions.Expect(warning).ToBeHiddenAsync(new() { Timeout = 15000 });
            Assert.Equal(seeded, await File.ReadAllTextAsync(SettingsPath));
            await Assertions.Expect(page.GetByTestId("settings-saved")).ToHaveCountAsync(0);

            await page.SetViewportSizeAsync(375, 812);
            await page.GetByTestId("settings-save").ClickAsync();
            await Assertions.Expect(warning).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("settings-purge-confirm")).ToHaveAttributeAsync("disabled", "");
            await AssertDialogFitsAsync(page);

            await page.GetByTestId("settings-purge-ack").ClickAsync();
            await Assertions.Expect(page.GetByTestId("settings-purge-confirm")).Not.ToHaveAttributeAsync("disabled", "", new() { Timeout = 10000 });
            await page.GetByTestId("settings-purge-confirm").ClickAsync();

            await Assertions.Expect(page.GetByTestId("settings-saved")).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(warning).ToBeHiddenAsync(new() { Timeout = 15000 });
            var saved = ReadSettings();
            Assert.False(saved.SourceSnapshotRetentionDryRun);
            Assert.Equal(30, saved.SourceSnapshotRetentionDays);
            await page.AssertNoBlazorErrorsAsync();
        });
    }

    [Fact]
    public async Task Enabling_retention_with_dry_run_already_off_asks_for_acknowledgement()
    {
        await WithSettingsAsync(new AppSettings { SourceSnapshotRetentionDays = 0, SourceSnapshotRetentionDryRun = false }, async seeded =>
        {
            var page = await OpenSettingsAsync("en", 1366, 768);

            var days = page.GetByTestId("settings-source-retention-days").Locator("input");
            await days.FillAsync("30");
            await days.BlurAsync();
            await page.GetByTestId("settings-save").ClickAsync();

            var warning = page.GetByTestId("settings-purge-warning");
            await Assertions.Expect(warning).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(warning).ToContainTextAsync("older than 30 days");
            Assert.Equal(seeded, await File.ReadAllTextAsync(SettingsPath));

            await page.GetByTestId("settings-purge-ack").ClickAsync();
            await page.GetByTestId("settings-purge-confirm").ClickAsync(new() { Timeout = 10000 });

            await Assertions.Expect(page.GetByTestId("settings-saved")).ToBeVisibleAsync(new() { Timeout = 15000 });
            Assert.Equal(30, ReadSettings().SourceSnapshotRetentionDays);
            await page.AssertNoBlazorErrorsAsync();
        });
    }

    [Fact]
    public async Task Turning_dry_run_back_on_saves_directly()
    {
        await WithSettingsAsync(new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = false }, async _ =>
        {
            var page = await OpenSettingsAsync("en", 1366, 768);

            await page.GetByTestId("settings-source-dry-run").ClickAsync(new() { Timeout = 15000 });
            await page.GetByTestId("settings-save").ClickAsync();

            await Assertions.Expect(page.GetByTestId("settings-saved")).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("settings-purge-warning")).ToBeHiddenAsync();
            Assert.True(ReadSettings().SourceSnapshotRetentionDryRun);
            await page.AssertNoBlazorErrorsAsync();
        });
    }

    // Con la simulación activa y con la purga ya borrando de verdad: cambiar otro campo no lo pide.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changing_another_field_saves_directly(bool dryRun)
    {
        await WithSettingsAsync(new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = dryRun }, async _ =>
        {
            var page = await OpenSettingsAsync("en", 1366, 768);

            var stale = page.GetByTestId("settings-stale-days").Locator("input");
            await stale.FillAsync("3");
            await stale.BlurAsync();
            await page.GetByTestId("settings-save").ClickAsync();

            await Assertions.Expect(page.GetByTestId("settings-saved")).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("settings-purge-warning")).ToBeHiddenAsync();
            var saved = ReadSettings();
            Assert.Equal(3, saved.StaleTableDays);
            Assert.Equal(dryRun, saved.SourceSnapshotRetentionDryRun);
            await page.AssertNoBlazorErrorsAsync();
        });
    }

    private async Task<IPage> OpenSettingsAsync(string culture, int width, int height)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        await page.GotoInteractiveAsync("/settings");
        await page.GetByTestId("settings-save").WaitForAsync(new() { Timeout = 30000 });
        return page;
    }

    // El diálogo abierto cabe en la ventana, sin desplazar la página en horizontal.
    private static async Task AssertDialogFitsAsync(IPage page)
    {
        var box = await page.GetByTestId("settings-purge-warning").BoundingBoxAsync();
        Assert.NotNull(box);
        var viewport = page.ViewportSize!;
        Assert.True(box.X >= 0 && box.X + box.Width <= viewport.Width, $"El aviso se sale de la ventana: x {box.X}, ancho {box.Width}, ventana {viewport.Width}.");
        foreach (var testId in new[] { "settings-purge-ack", "settings-purge-cancel", "settings-purge-confirm" })
        {
            var b = await page.GetByTestId(testId).BoundingBoxAsync();
            Assert.NotNull(b);
            Assert.True(b.X >= 0 && b.X + b.Width <= viewport.Width, $"{testId} se sale de la ventana: x {b.X}, ancho {b.Width}, ventana {viewport.Width}.");
        }

        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"), "Ajustes se desplaza en horizontal.");
    }

    private AppSettings ReadSettings() =>
        JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonDefaults.Options)!;

    // Siembra un settings.json completo (para que el guardado pase la validación) y lo restaura al final.
    private async Task WithSettingsAsync(AppSettings settings, Func<string, Task> body)
    {
        var original = File.Exists(SettingsPath) ? await File.ReadAllTextAsync(SettingsPath) : null;
        try
        {
            var seeded = JsonSerializer.Serialize(settings, JsonDefaults.Options);
            await File.WriteAllTextAsync(SettingsPath, seeded);
            await body(seeded);
        }
        finally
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
}
