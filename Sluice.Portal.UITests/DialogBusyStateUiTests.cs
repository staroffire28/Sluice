using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U9: guardar y eliminar desde un diálogo puede tardar (el lock de ejecución del pipeline espera
// hasta 15 s). Mientras la acción corre, el botón de confirmar sale ocupado (indicador y deshabilitado)
// y el de cancelar deshabilitado; un segundo clic o Enter no la lanza otra vez. Al terminar, bien o
// con error, los botones vuelven a su estado. La lentitud se provoca reteniendo el lock desde el test,
// como en ParquetDeleteUiTests. Esc sí cierra el diálogo a mitad (límite conocido): la acción corre
// igualmente una sola vez y su resultado sale en un toast de la página.
[Collection("blazor-ui")]
public sealed class DialogBusyStateUiTests
{
    private const string BusyMessage = "This pipeline has a job running: wait for it to finish or cancel it before changing its source, its destination or what to do with rows deleted in F&O.";
    private const string FlaggedMode = "Load them flagged (IsDelete = 1, other columns empty)";

    private readonly BlazorAppFixture _fx;

    public DialogBusyStateUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Saving_a_pipeline_that_waits_for_the_run_lock_is_busy_and_saves_once()
    {
        const string id = "pipe-busy-save";
        var context = await _fx.NewAuthenticatedContextAsync();
        var api = context.APIRequest;
        await PostAsync(api, "/api/pipelines", new Pipeline
        {
            Id = id, Name = "Busy Save Pipeline", SourceId = "conn-src-ui", DestinationId = "conn-dst-ui", Enabled = false,
        });

        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await OpenPipelineEditorAsync(page, id);
            // Otro modo de borrado: el guardado toma el lock de ejecución.
            await page.GetByTestId("pipe-delete-mode").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.FluentOption(FlaggedMode).ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            var save = page.GetByTestId("pipe-save");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, id, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(save);
                await ExpectBusyAsync(save, page.GetByTestId("pipe-cancel"));
                await save.ClickAsync(new LocatorClickOptions { Force = true });
            }

            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 15000 });
            await Assertions.Expect(page.GetByText("Saved").First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
            await ExpectEntryCountAsync("pipeline.update", id, 1);

            // Al volver a abrirlo, nada queda ocupado.
            await OpenPipelineEditorAsync(page, id);
            await ExpectIdleAsync(save, page.GetByTestId("pipe-cancel"));
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{id}?wipe=true");
            await context.CloseAsync();
        }
    }

    [Fact]
    public async Task Deleting_a_pipeline_that_waits_for_the_run_lock_is_busy_and_deletes_once()
    {
        const string id = "pipe-busy-delete";
        const string name = "Busy Delete Pipeline";
        var context = await _fx.NewAuthenticatedContextAsync();
        var api = context.APIRequest;
        await PostAsync(api, "/api/pipelines", new Pipeline
        {
            Id = id, Name = name, SourceId = "conn-src-ui", DestinationId = "conn-dst-ui", Enabled = false,
        });

        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await OpenPipelineDeleteAsync(page, id);

            var confirm = page.GetByTestId("pipe-delete-confirm");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, id, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(confirm);
                await ExpectBusyAsync(confirm, page.DialogButton("Cancel"));
                await confirm.ClickAsync(new LocatorClickOptions { Force = true });
            }

            await Assertions.Expect(page.GetByText($"{name} deleted").First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"actions-{id}")).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 10000 });
            await Assertions.Expect(confirm).ToBeHiddenAsync();
            await ExpectEntryCountAsync("pipeline.delete", id, 1);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{id}?wipe=true");
            await context.CloseAsync();
        }
    }

    // Conexiones: cambiar la base de datos de un destino que usa un pipeline toma su lock.
    [Fact]
    public async Task Saving_a_destination_that_waits_for_the_run_lock_is_busy_and_saves_once()
    {
        const string destId = "conn-dst-busy-save";
        const string pipelineId = "pipe-busy-dst";
        var context = await _fx.NewAuthenticatedContextAsync();
        var api = context.APIRequest;
        await PostAsync(api, "/api/connections", new Connection
        {
            Id = destId, Name = "Busy Save Dest", Role = ConnectionRole.Destination, Type = "sqlserver",
            Config = new Dictionary<string, string?> { ["host"] = "bogus", ["database"] = "db1" },
        });
        await PostAsync(api, "/api/pipelines", new Pipeline
        {
            Id = pipelineId, Name = "Busy Dest Pipeline", SourceId = "conn-src-ui", DestinationId = destId, Enabled = false,
        });

        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/destinations");
            await page.GetByTestId($"dst-actions-{destId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
            await page.GetByTestId($"dst-edit-{destId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.GetByTestId("dst-database").Locator("input").FillAsync("db2", new LocatorFillOptions { Timeout = 10000 });

            var save = page.GetByTestId("dst-save");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, pipelineId, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(save);
                await ExpectBusyAsync(save, page.GetByTestId("dst-cancel"));
                await save.ClickAsync(new LocatorClickOptions { Force = true });
            }

            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 15000 });
            await Assertions.Expect(page.GetByText("Saved").First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
            await ExpectEntryCountAsync("connection.update", destId, 1);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=true");
            await api.DeleteAsync($"/api/connections/{destId}");
            await context.CloseAsync();
        }
    }

    // Con error tras la espera (el pipeline tiene un job en curso): el aviso sale como hoy, el diálogo
    // sigue abierto con los botones de nuevo activos y el foco en Guardar, no perdido en la página.
    [Fact]
    public async Task A_save_that_fails_after_waiting_restores_the_buttons_and_the_focus_on_save()
    {
        const string id = BlazorAppFixture.QueuePipelineId;
        var before = CountEntries("pipeline.update", id);
        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await OpenPipelineEditorAsync(page, id);
            await page.GetByTestId("pipe-delete-mode").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.FluentOption(FlaggedMode).ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            var save = page.GetByTestId("pipe-save");
            var cancel = page.GetByTestId("pipe-cancel");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, id, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(save);
                await ExpectBusyAsync(save, cancel);
            }

            await Assertions.Expect(page.GetByText(BusyMessage).First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            await Assertions.Expect(save).ToBeVisibleAsync();
            await ExpectIdleAsync(save, cancel);
            // Como antes de U9: el foco vuelve al botón de guardar, no se pierde en la página.
            await Assertions.Expect(save).ToBeFocusedAsync(new LocatorAssertionsToBeFocusedOptions { Timeout = 10000 });
            await ExpectEntryCountAsync("pipeline.update", id, before + 1);

            // Sin nada en curso, Esc cierra el diálogo como siempre.
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    // Esc a mitad de la acción cierra el diálogo (no se bloquea: ver el informe de U9), pero el
    // borrado corre una sola vez y su resultado sale en el toast de la página.
    [Fact]
    public async Task Escape_during_a_delete_closes_the_dialog_and_the_delete_still_runs_once_with_its_toast()
    {
        const string id = "pipe-busy-esc";
        const string name = "Busy Esc Pipeline";
        var context = await _fx.NewAuthenticatedContextAsync();
        var api = context.APIRequest;
        await PostAsync(api, "/api/pipelines", new Pipeline
        {
            Id = id, Name = name, SourceId = "conn-src-ui", DestinationId = "conn-dst-ui", Enabled = false,
        });

        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await OpenPipelineDeleteAsync(page, id);

            var confirm = page.GetByTestId("pipe-delete-confirm");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, id, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(confirm);
                await ExpectBusyAsync(confirm, page.DialogButton("Cancel"));
                await page.Keyboard.PressAsync("Escape");
                await Assertions.Expect(confirm).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            }

            await Assertions.Expect(page.GetByText($"{name} deleted").First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"actions-{id}")).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 10000 });
            await ExpectEntryCountAsync("pipeline.delete", id, 1);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{id}?wipe=true");
            await context.CloseAsync();
        }
    }

    // Esc a mitad de un guardado que acaba en error: el diálogo ya está cerrado, y el error se ve
    // igualmente en el toast de la página.
    [Fact]
    public async Task Escape_during_a_save_that_fails_still_shows_the_error_toast()
    {
        const string id = BlazorAppFixture.QueuePipelineId;
        var before = CountEntries("pipeline.update", id);
        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await OpenPipelineEditorAsync(page, id);
            await page.GetByTestId("pipe-delete-mode").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.FluentOption(FlaggedMode).ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            var save = page.GetByTestId("pipe-save");
            using (await PipelineRunLock.AcquireAsync(_fx.DataDir, id, TimeSpan.FromSeconds(10)))
            {
                await PressEnterTwiceAsync(save);
                await ExpectBusyAsync(save, page.GetByTestId("pipe-cancel"));
                await page.Keyboard.PressAsync("Escape");
                await Assertions.Expect(save).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = 10000 });
            }

            await Assertions.Expect(page.GetByText(BusyMessage).First).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            await ExpectEntryCountAsync("pipeline.update", id, before + 1);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
        }
    }

    private static async Task OpenPipelineEditorAsync(IPage page, string pipelineId)
    {
        await page.GetByTestId($"actions-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await page.GetByTestId($"edit-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId("pipe-save")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
    }

    private static async Task OpenPipelineDeleteAsync(IPage page, string pipelineId)
    {
        await page.GetByTestId($"actions-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await page.GetByTestId($"delete-{pipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId("pipe-delete-confirm")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
    }

    // Dos Enter seguidos sobre el botón, sin esperar al repintado: el segundo no debe lanzar otra acción.
    private static async Task PressEnterTwiceAsync(ILocator button)
    {
        await button.FocusAsync();
        await button.Page.Keyboard.PressAsync("Enter");
        await button.Page.Keyboard.PressAsync("Enter");
    }

    // fluent-button pone disabled en el host: se mira el atributo, no ToBeDisabledAsync. El indicador de
    // Loading es un fluent-spinner junto al botón.
    private static async Task ExpectBusyAsync(ILocator confirm, ILocator cancel)
    {
        var options = new LocatorAssertionsToHaveAttributeOptions { Timeout = 5000 };
        await Assertions.Expect(confirm).ToHaveAttributeAsync("disabled", "", options);
        await Assertions.Expect(cancel).ToHaveAttributeAsync("disabled", "", options);
        Assert.True(await confirm.EvaluateAsync<bool>("e => !!(e.querySelector('fluent-spinner') || e.parentElement?.querySelector('fluent-spinner'))"),
            "Sin indicador de carga: " + await confirm.EvaluateAsync<string>("e => e.parentElement.outerHTML"));
    }

    private static async Task ExpectIdleAsync(ILocator confirm, ILocator cancel)
    {
        var options = new LocatorAssertionsToHaveAttributeOptions { Timeout = 10000 };
        await Assertions.Expect(confirm).Not.ToHaveAttributeAsync("disabled", "", options);
        await Assertions.Expect(cancel).Not.ToHaveAttributeAsync("disabled", "", options);
    }

    // Tras un margen para que un segundo envío, si lo hubiera, llegue también al registro.
    private async Task ExpectEntryCountAsync(string action, string id, int expected)
    {
        await Task.Delay(TimeSpan.FromSeconds(2));
        Assert.Equal(expected, CountEntries(action, id));
    }

    // Entradas del registro de actividad para esa acción y ese pipeline o conexión.
    private int CountEntries(string action, string id)
    {
        var dir = Path.Combine(_fx.DataDir, "logs");
        if (!Directory.Exists(dir))
        {
            return 0;
        }

        var count = 0;
        foreach (var file in Directory.GetFiles(dir, "activity-*.jsonl"))
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var entry = JsonSerializer.Deserialize<ActivityLogEntry>(line, JsonDefaults.Options);
                if (entry is not null && entry.Action == action && (entry.PipelineId == id || entry.Target == id))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static async Task PostAsync<T>(IAPIRequestContext api, string url, T body)
    {
        var response = await api.PostAsync(url, new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(body, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(response.Ok, $"{url}: HTTP {response.Status} {await response.TextAsync()}");
    }
}
