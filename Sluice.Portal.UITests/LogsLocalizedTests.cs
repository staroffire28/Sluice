using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// Logs pinta las entradas con clave en el idioma elegido y la búsqueda las encuentra por ese texto.
[Collection("blazor-ui")]
public sealed class LogsLocalizedTests
{
    private const string Folder = "2026-10-01T00.00.00Z";

    private readonly BlazorAppFixture _fx;

    public LogsLocalizedTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es", "Pipeline Logs Loc atrasado: 3 snapshot(s)", "atrasado")]
    [InlineData("en", "Pipeline Logs Loc is behind: 3 closed snapshot(s)", "is behind")]
    public async Task Keyed_entries_are_shown_and_found_in_the_chosen_language(string culture, string shown, string search)
    {
        var entry = new ActivityLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
            Source = "system",
            Level = "warning",
            Action = "pipeline.lag",
            Message = $"Pipeline Logs Loc atrasado: 3 snapshot(s) cerrado(s) sin procesar; el más antiguo ({Folder}) espera desde hace 5 h (umbral 4 h).",
            MessageKey = "Activity.Pipeline.Lag",
            MessageArgs = ["Logs Loc", 3, Folder, 5.0, 4],
        };
        var file = Path.Combine(_fx.DataDir, "logs", "activity-uitest-localized.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Una entrada por línea, como la escribe ActivityLogStore (JsonDefaults indenta).
        var line = JsonSerializer.Serialize(entry, JsonDefaults.Options).Replace("\r", "").Replace("\n", " ");
        await File.WriteAllTextAsync(file, line + Environment.NewLine);

        try
        {
            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
            await page.GotoInteractiveAsync("/logs");

            var searchInput = page.GetByTestId("logs-search").Locator("input");
            await searchInput.FillAsync(search, new LocatorFillOptions { Timeout = 10000 });
            await searchInput.BlurAsync();

            await Assertions.Expect(page.GetByText(shown).First).ToBeVisibleAsync(new() { Timeout = 15000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            // El DataDir es de toda la colección: la entrada sembrada no debe salir en otros tests de Logs.
            File.Delete(file);
        }
    }
}
