using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U4: estados de snapshot, nivel de Logs (opciones, insignia y CSV) y etiquetas de Analytics en el
// idioma elegido, no el valor interno en inglés.
[Collection("blazor-ui")]
public sealed class TranslatedLabelsUiTests
{
    private readonly BlazorAppFixture _fx;

    public TranslatedLabelsUiTests(BlazorAppFixture fx) => _fx = fx;

    // Origen local con 3 snapshots: el primero procesado, el segundo el último cerrado y el tercero
    // el que el changelog dice que se está escribiendo.
    [Fact]
    public async Task Snapshot_states_are_translated()
    {
        const string container = "snapui";
        const string connectionId = "conn-snap-states";
        const string pipelineId = "pipe-snap-states";
        const string pipelineName = "Snapshot States";
        string[] folders = ["2026-01-01T00.00.00Z", "2026-01-02T00.00.00Z", "2026-01-03T00.00.00Z"];
        var root = Path.Combine(_fx.LocalSourceRoot, container);
        foreach (var folder in folders)
        {
            Directory.CreateDirectory(Path.Combine(root, folder));
        }

        Directory.CreateDirectory(Path.Combine(root, "Changelog"));
        await File.WriteAllTextAsync(Path.Combine(root, "Changelog", "changelog.info"), folders[2]);

        var page = await NewSpanishPageAsync();
        var api = page.Context.APIRequest;
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = "Snapshot States Local",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = container },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        var stateDir = Path.Combine(_fx.DataDir, pipelineId, "state");
        Directory.CreateDirectory(stateDir);
        await File.WriteAllTextAsync(
            Path.Combine(stateDir, "pipeline_state.json"),
            JsonSerializer.Serialize(new PipelineState { PipelineId = pipelineId, LastProcessedSnapshot = folders[0] }, JsonDefaults.Options));
        try
        {
            await page.GotoInteractiveAsync("/snapshots");
            await page.GetByTestId("snapshots-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });

            foreach (var (folder, label) in folders.Zip(["Procesado", "Consolidado", "Sin cerrar"]))
            {
                var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { HasText = folder });
                await Assertions.Expect(row).ToContainTextAsync(label, new() { Timeout = 15000 });
            }

            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Logs_level_is_translated_in_filter_badge_and_csv()
    {
        const string message = "entrada-nivel-traducido";
        var entry = new ActivityLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
            Source = "system",
            Level = "warning",
            Action = "test.level",
            Message = message,
        };
        var file = Path.Combine(_fx.DataDir, "logs", "activity-uitest-level.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var line = JsonSerializer.Serialize(entry, JsonDefaults.Options).Replace("\r", "").Replace("\n", " ");
        await File.WriteAllTextAsync(file, line + Environment.NewLine);
        try
        {
            var page = await NewSpanishPageAsync();
            await page.GotoInteractiveAsync("/logs");
            var search = page.GetByTestId("logs-search").Locator("input");
            await search.FillAsync(message, new LocatorFillOptions { Timeout = 10000 });
            await search.BlurAsync();

            var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { HasText = "test.level" });
            await Assertions.Expect(row.Locator("fluent-badge[color=warning]")).ToHaveTextAsync("Aviso", new() { Timeout = 15000 });
            // La opción del filtro (cerrado, así que sin :visible).
            await Assertions.Expect(page.Locator("fluent-option", new() { HasTextRegex = new System.Text.RegularExpressions.Regex(@"^\s*Aviso\s*$") })).ToHaveCountAsync(1);

            var csv = await page.Context.APIRequest.GetAsync($"/api/logs/export?search={message}");
            Assert.True(csv.Ok, $"CSV: HTTP {csv.Status}");
            Assert.Contains(",Aviso,", await csv.TextAsync());
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(file);
        }
    }

    // La fixture tiene un job Parcial y un Reconcile terminado; la cola tiene la etapa SQL.
    [Fact]
    public async Task Analytics_labels_are_translated()
    {
        var page = await NewSpanishPageAsync();
        await page.GotoInteractiveAsync("/analytics");
        var charts = page.Locator(".apexcharts-canvas");
        foreach (var label in new[] { "Parcial", "Reconciliar", "SQL" })
        {
            await Assertions.Expect(charts.Filter(new LocatorFilterOptions { HasText = label }).First).ToBeVisibleAsync(new() { Timeout = 15000 });
        }

        var text = string.Join(" | ", await charts.AllTextContentsAsync());
        Assert.DoesNotContain("Partial", text);
        Assert.DoesNotContain("Sql", text);
        await page.AssertNoBlazorErrorsAsync();
    }

    private async Task<IPage> NewSpanishPageAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync("/culture/set?culture=es&redirectUri=%2F");
        return page;
    }

    private static async Task PostJsonAsync(IAPIRequestContext api, string url, object body)
    {
        var response = await api.PostAsync(url, new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(body, body.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(response.Ok, $"POST {url}: HTTP {response.Status} {await response.TextAsync()}");
    }
}
