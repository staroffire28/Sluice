using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U6: el foco no se pierde al quitar de la cola ni al llegar a la última página (y ambos cambios se
// anuncian en una región viva), los botones de cada fila llevan el nombre de la fila y Ayuda marca
// la página actual. La etiqueta de la búsqueda de columnas de Catálogo se valida en la demo: la
// fixture no tiene un esquema CDM con columnas.
[Collection("blazor-ui")]
public sealed class A11yFocusNamesUiTests
{
    private readonly BlazorAppFixture _fx;

    public A11yFocusNamesUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Removing_a_queued_run_keeps_the_focus_and_announces_it()
    {
        var stateDir = Path.Combine(_fx.DataDir, BlazorAppFixture.QueuePipelineId, "state");
        var queued = Path.Combine(stateDir, "queued_run.json");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(queued, "{\"type\":\"incremental\",\"requestedAt\":\"2026-10-18T10:15:00+00:00\"}");
        try
        {
            var page = await NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            var unqueue = page.GetByTestId($"unqueue-{BlazorAppFixture.QueuePipelineId}");
            await unqueue.FocusAsync(new() { Timeout = 30000 });
            await page.Keyboard.PressAsync("Enter");

            var status = page.GetByTestId($"unqueue-status-{BlazorAppFixture.QueuePipelineId}");
            await Assertions.Expect(status).ToHaveAttributeAsync("role", "status");
            await Assertions.Expect(status).ToBeFocusedAsync(new() { Timeout = 10000 });
            await Assertions.Expect(status).Not.ToBeEmptyAsync();
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(queued);
        }
    }

    // El Panel reutiliza el mismo componente al cambiar de pipeline: el resultado de quitar de la
    // cola del pipeline A no se queda bajo el pipeline B.
    [Fact]
    public async Task Unqueue_result_does_not_follow_to_another_pipeline_on_the_dashboard()
    {
        var stateDir = Path.Combine(_fx.DataDir, BlazorAppFixture.QueuePipelineId, "state");
        var queued = Path.Combine(stateDir, "queued_run.json");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(queued, "{\"type\":\"incremental\",\"requestedAt\":\"2026-10-18T10:15:00+00:00\"}");
        try
        {
            var page = await NewPageAsync();
            await page.GotoInteractiveAsync("/");
            await page.GetByTestId("dashboard-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption("Queue Pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.GetByTestId($"unqueue-{BlazorAppFixture.QueuePipelineId}").ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"unqueue-status-{BlazorAppFixture.QueuePipelineId}")).Not.ToBeEmptyAsync(new() { Timeout = 10000 });

            await page.GetByTestId("dashboard-pipeline").ClickAsync();
            await page.FluentOption("UI Pipeline").ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"unqueue-status-{BlazorAppFixture.PipelineId}")).ToBeEmptyAsync(new() { Timeout = 10000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(queued);
        }
    }

    // 30 entradas con la misma búsqueda: dos páginas de Logs (25 por página).
    [Fact]
    public async Task Reaching_the_last_page_keeps_the_focus_on_the_page_status()
    {
        const string token = "entrada-paginacion-foco";
        var now = DateTimeOffset.UtcNow;
        var lines = Enumerable.Range(0, 30).Select(i => JsonSerializer.Serialize(new ActivityLogEntry
        {
            Timestamp = now.AddMinutes(-i - 1),
            Source = "system",
            Level = "info",
            Action = "test.paging",
            Message = $"{token} {i}",
        }, JsonDefaults.Options).Replace("\r", "").Replace("\n", " "));
        var file = Path.Combine(_fx.DataDir, "logs", "activity-uitest-paging.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllLinesAsync(file, lines);
        try
        {
            var page = await NewPageAsync();
            await page.GotoInteractiveAsync("/logs");
            var search = page.GetByTestId("logs-search").Locator("input");
            await search.FillAsync(token, new LocatorFillOptions { Timeout = 10000 });
            await search.BlurAsync();

            var status = page.GetByTestId("page-status");
            await Assertions.Expect(status).ToHaveAttributeAsync("role", "status");
            await Assertions.Expect(status).ToContainTextAsync("1 / 2", new() { Timeout = 15000 });

            await page.GetByTestId("page-next").FocusAsync();
            await page.Keyboard.PressAsync("Enter");

            await Assertions.Expect(status).ToContainTextAsync("2 / 2", new() { Timeout = 10000 });
            await Assertions.Expect(status).ToBeFocusedAsync(new() { Timeout = 10000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Row_buttons_are_named_after_their_row()
    {
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/pipelines");
        await Assertions.Expect(page.GetByTestId($"actions-{BlazorAppFixture.PipelineId}"))
            .ToHaveAttributeAsync("aria-label", "Actions UI Pipeline", new() { Timeout = 15000 });

        await page.GotoInteractiveAsync("/sources");
        await Assertions.Expect(page.GetByTestId("src-actions-conn-src-ui"))
            .ToHaveAttributeAsync("aria-label", "Actions UI Source", new() { Timeout = 15000 });

        await page.GotoInteractiveAsync("/tables");
        await page.SelectTablesPipelineAsync();
        var entity = BlazorAppFixture.TableNames[0];
        await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = $"Actions {entity}", Exact = true }))
            .ToBeVisibleAsync(new() { Timeout = 30000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Help_marks_the_current_page()
    {
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/ayuda/introduction");

        var current = page.Locator(".docs-nav a[aria-current=page]");
        await Assertions.Expect(current).ToHaveCountAsync(1, new() { Timeout = 15000 });
        await Assertions.Expect(current).ToHaveAttributeAsync("href", "/ayuda/introduction");
    }

    private async Task<IPage> NewPageAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync("/culture/set?culture=en&redirectUri=%2F");
        return page;
    }
}
