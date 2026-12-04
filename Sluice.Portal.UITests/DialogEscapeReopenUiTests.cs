using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.UITests;

// Un diálogo de formulario (InlineDialog) cerrado con Esc tiene que poder volver a abrirse con el
// mismo botón, sin navegar fuera de la página, y tras Cancelar también. Al reabrir se ve el contenido
// de la nueva apertura, no el de la anterior. FluentDialog no avisaba del cierre con Esc a los
// diálogos declarativos: la página creía el diálogo abierto y el botón de abrir no hacía nada.
[Collection("blazor-ui")]
public sealed class DialogEscapeReopenUiTests
{
    private const string FlaggedMode = "Load them flagged (IsDelete = 1, other columns empty)";

    private readonly BlazorAppFixture _fx;

    public DialogEscapeReopenUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task The_pipeline_editor_reopens_after_escape_and_after_cancel()
    {
        await WithPageAsync("/pipelines", async page =>
        {
            var save = page.GetByTestId("pipe-save");
            var name = page.GetByTestId("pipe-name").Locator("input");
            var open = () => OpenFromMenuAsync(page, $"actions-{BlazorAppFixture.PipelineId}", $"edit-{BlazorAppFixture.PipelineId}", save);

            await open();
            await name.FillAsync("Stale name", new LocatorFillOptions { Timeout = 10000 });
            await EscapeAsync(page, save);

            await open();
            // Lo escrito antes de Esc no reaparece: el formulario se carga de nuevo con el pipeline.
            await Assertions.Expect(name).ToHaveValueAsync("UI Pipeline");
            // Abrir y cerrar un desplegable dentro del diálogo no lo cierra (su toggle también sube).
            await page.GetByTestId("pipe-delete-mode").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.FluentOption(FlaggedMode).ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await Assertions.Expect(save).ToBeVisibleAsync();

            await page.GetByTestId("pipe-cancel").ClickAsync();
            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
            await EscapeAsync(page, save);
            await open();
        });
    }

    [Fact]
    public async Task The_pipeline_delete_confirmation_reopens_after_escape_without_the_previous_choice()
    {
        await WithPageAsync("/pipelines", async page =>
        {
            var confirm = page.GetByTestId("pipe-delete-confirm");
            var wipe = page.Locator("fluent-dialog fluent-checkbox:visible");
            var open = () => OpenFromMenuAsync(page, $"actions-{BlazorAppFixture.PipelineId}", $"delete-{BlazorAppFixture.PipelineId}", confirm);

            await open();
            await wipe.ClickAsync();
            Assert.True(await wipe.EvaluateAsync<bool>("e => e.checked"));
            await EscapeAsync(page, confirm);

            await open();
            Assert.False(await wipe.EvaluateAsync<bool>("e => e.checked"), "La casilla de borrar el estado sigue marcada al reabrir.");
            await page.DialogButton("Cancel").ClickAsync();
            await Assertions.Expect(confirm).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
            await EscapeAsync(page, confirm);
            // Esc no borró nada: el pipeline sigue en la lista.
            await Assertions.Expect(page.GetByTestId($"actions-{BlazorAppFixture.PipelineId}")).ToBeVisibleAsync();
        });
    }

    [Fact]
    public async Task The_pipeline_reset_confirmation_reopens_after_escape_and_after_cancel()
    {
        await WithPageAsync("/pipelines", async page =>
        {
            var confirm = page.GetByTestId("pipe-reset-confirm");
            var open = () => OpenFromMenuAsync(page, $"actions-{BlazorAppFixture.PipelineId}", $"reset-{BlazorAppFixture.PipelineId}", confirm);

            await open();
            await EscapeAsync(page, confirm);
            await open();
            await page.DialogButton("Cancel").ClickAsync();
            await Assertions.Expect(confirm).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
            await EscapeAsync(page, confirm);
        });
    }

    [Fact]
    public async Task The_destination_editor_reopens_after_escape_and_after_cancel()
    {
        await WithPageAsync("/destinations", async page =>
        {
            var save = page.GetByTestId("dst-save");
            var open = () => OpenFromMenuAsync(page, "dst-actions-conn-dst-ui", "dst-edit-conn-dst-ui", save);

            await open();
            await EscapeAsync(page, save);

            await open();
            await page.GetByTestId("dst-cancel").ClickAsync();
            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
            await EscapeAsync(page, save);
            await open();
        });
    }

    [Fact]
    public async Task The_source_editor_reopens_after_escape_and_after_cancel()
    {
        await WithPageAsync("/sources", async page =>
        {
            var save = page.GetByTestId("src-save");
            var name = page.GetByTestId("src-name").Locator("input");
            var open = () => OpenFromMenuAsync(page, "src-actions-conn-src-ui", "src-edit-conn-src-ui", save);

            await open();
            await name.FillAsync("Stale name", new LocatorFillOptions { Timeout = 10000 });
            await EscapeAsync(page, save);

            await open();
            await Assertions.Expect(name).ToHaveValueAsync("UI Source");
            await page.GetByTestId("src-cancel").ClickAsync();
            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
        });
    }

    [Fact]
    public async Task The_parquet_restore_points_dialog_reopens_after_escape_and_after_close()
    {
        await WithPageAsync($"/parquet?pipeline={BlazorAppFixture.PortalPipelineId}", async page =>
        {
            // Los puntos que lista dependen de si ParquetVersionsUiTests ya restauró el suyo: se mira el
            // botón Cerrar del diálogo, que está siempre.
            var close = page.DialogButton("Close");
            var open = async () =>
            {
                await page.GetByTestId("parquet-restore-points").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
                await Assertions.Expect(close).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
            };

            await open();
            await EscapeAsync(page, close);
            await open();
            await close.ClickAsync();
            await Assertions.Expect(close).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await open();
        });
    }

    // La confirmación de purga de Ajustes se abre al guardar: tras Esc, volver a guardar la abre otra
    // vez, con el acuse sin marcar, y no se ha guardado nada.
    [Fact]
    public async Task The_settings_purge_confirmation_reopens_after_escape_with_the_acknowledgement_cleared()
    {
        var path = Path.Combine(_fx.DataDir, "settings.json");
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        var seeded = JsonSerializer.Serialize(new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = true }, JsonDefaults.Options);
        await File.WriteAllTextAsync(path, seeded);
        try
        {
            await WithPageAsync("/settings", async page =>
            {
                var warning = page.GetByTestId("settings-purge-warning");
                var confirm = page.GetByTestId("settings-purge-confirm");
                var open = async () =>
                {
                    await page.GetByTestId("settings-save").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
                    await Assertions.Expect(warning).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
                };

                await page.GetByTestId("settings-source-dry-run").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
                await open();
                await page.GetByTestId("settings-purge-ack").ClickAsync();
                await Assertions.Expect(confirm).Not.ToHaveAttributeAsync("disabled", "", new LocatorAssertionsToHaveAttributeOptions { Timeout = 10000 });
                await EscapeAsync(page, warning);

                await open();
                await Assertions.Expect(confirm).ToHaveAttributeAsync("disabled", "", new LocatorAssertionsToHaveAttributeOptions { Timeout = 10000 });
                await page.GetByTestId("settings-purge-cancel").ClickAsync();
                // Se espera al botón, que solo se oculta cuando el diálogo termina de cerrarse: Cancelar
                // quita el aviso del DOM antes, y al reabrir enseguida el aviso se vería dentro del diálogo
                // que aún se desvanece, con lo que Esc llegaría antes de que se abra.
                await Assertions.Expect(confirm).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
                await open();
                await EscapeAsync(page, warning);
                Assert.Equal(seeded, await File.ReadAllTextAsync(path));
            });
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

    private async Task WithPageAsync(string url, Func<IPage, Task> body)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync(url);
            await body(page);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    // Abre el diálogo desde el menú de acciones de la fila y comprueba que se ve.
    private static async Task OpenFromMenuAsync(IPage page, string actionsTestId, string itemTestId, ILocator inDialog)
    {
        await page.GetByTestId(actionsTestId).ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await page.GetByTestId(itemTestId).ClickAsync(new LocatorClickOptions { Timeout = 15000 });
        await Assertions.Expect(inDialog).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
    }

    private static async Task EscapeAsync(IPage page, ILocator inDialog)
    {
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(inDialog).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
    }
}
