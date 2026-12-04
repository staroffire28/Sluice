using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// Diseño a 1366px: el mensaje de Logs se lee (antes, unos 5 caracteres) y Logs nombra el pipeline
// por su nombre; Tables no se desplaza en horizontal; y el KPI de snapshot de Snapshots no se parte.
[Collection("blazor-ui")]
public sealed class DesignLayoutUiTests
{
    private readonly BlazorAppFixture _fx;

    public DesignLayoutUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Logs_message_is_readable_and_names_the_pipeline()
    {
        var entry = new ActivityLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-5),
            Source = "user",
            Level = "info",
            Action = "pipeline.run",
            PipelineId = BlazorAppFixture.PipelineId,
            JobId = "job-pipe-ui-20261024041911-c48fd6",
            Channel = "api",
            Client = "::ffff:172.29.0.1 · s:abcd1234",
            Message = $"Ejecución Incremental del pipeline {BlazorAppFixture.PipelineId} (job job-pipe-ui-20261024041911-c48fd6).",
            MessageKey = "Activity.Pipeline.Run",
            MessageArgs = ["Incremental", BlazorAppFixture.PipelineId, "job-pipe-ui-20261024041911-c48fd6"],
        };
        var file = Path.Combine(_fx.DataDir, "logs", "activity-uitest-layout.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(entry, JsonDefaults.Options).Replace("\r", "").Replace("\n", " ") + Environment.NewLine);
        try
        {
            var page = await NewPageAsync(1366, 768);
            await page.GotoInteractiveAsync("/logs");
            var search = page.GetByTestId("logs-search").Locator("input");
            await search.FillAsync("c48fd6", new LocatorFillOptions { Timeout = 10000 });
            await search.BlurAsync();

            var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { HasText = "pipeline.run" });
            var message = row.GetByRole(AriaRole.Gridcell).Nth(5);
            await Assertions.Expect(message).ToContainTextAsync("UI Pipeline", new() { Timeout = 15000 });
            var box = await message.Locator(".cell-ellipsis").BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.True(box.Width >= 190, $"La columna Mensaje mide {box.Width}px.");
            await Assertions.Expect(row.GetByRole(AriaRole.Gridcell).Nth(6)).ToHaveTextAsync("UI Pipeline");
            Assert.True(await row.GetByTestId("log-date").EvaluateAsync<bool>(
                "e => e.getBoundingClientRect().right <= e.closest('[role=gridcell]').getBoundingClientRect().right - 1"), "La fecha se recorta.");
            Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"), "Logs se desplaza en horizontal.");
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(file);
        }
    }

    // El peor caso de ancho, sembrado por el propio test y deshecho al terminar: la tabla de nombre
    // largo, en pausa (interruptor más insignia en Sync), con marca de agua y último dato en una fecha
    // y hora fijas de ancho máximo y en el navegador en UTC, para que no dependa de la hora ni de la
    // zona en que se ejecute. Con Segoe UI el 1 es la cifra más estrecha y el 4 la más ancha, y "AM"
    // es más ancho que "PM": día 24, mes 10, minuto 44 y, en inglés (12 h), las 10 de la mañana; en
    // español (24 h), las 23. El último dato queda antiguo (en negrita, más ancho). Y datos reales de
    // una tabla así: un recuento de 10 cifras (decenas de millones de filas en D365, con margen), una
    // divergencia del 100 % con el aviso de informe parcial (un reporte de conciliación sembrado) y el
    // estado "ok", el único que guarda hoy una tabla (IngestExecutor).
    [Theory]
    [InlineData("en", 10, "10/24/2026 10:44 AM")]
    [InlineData("es", 23, "24/10/2026 23:44")]
    public async Task Tables_does_not_scroll_horizontally_at_1366(string culture, int hour, string expectedDate)
    {
        const string longEntity = "generaljournalaccountentry";
        var at = new DateTimeOffset(2026, 10, 24, hour, 44, 0, TimeSpan.Zero);
        var stateDir = Path.Combine(_fx.DataDir, BlazorAppFixture.PipelineId, "state");
        var statePath = Path.Combine(stateDir, "pipeline_state.json");
        var pausedPath = Path.Combine(stateDir, "paused_tables.json");
        var original = await File.ReadAllTextAsync(statePath);
        var originalPaused = File.Exists(pausedPath) ? await File.ReadAllTextAsync(pausedPath) : null;
        var state = JsonSerializer.Deserialize<PipelineState>(original, JsonDefaults.Options)!;
        var tables = new Dictionary<string, TableState>(state.Tables)
        {
            // Con la marca de columnas (botón junto al estado).
            [longEntity] = state.Tables[BlazorAppFixture.TableNames[0]] with
            {
                RowCount = 4_444_444_444, Status = "ok", Watermark = at, LastLoad = at,
                TypeMismatches = [new ColumnTypeMismatch("Qty", "INT", "DECIMAL(38,6)")],
                ColumnsNotInSource = ["Vanished"],
            },
        };
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(state with { Tables = tables }, JsonDefaults.Options));
        await File.WriteAllTextAsync(pausedPath, JsonSerializer.Serialize(new { Paused = new[] { longEntity } }, JsonDefaults.Options));

        // Reporte de conciliación del pipeline: sin puntero "latest-", el store elige el más reciente.
        var reportDir = Path.Combine(_fx.DataDir, "reports", "reconcile");
        var reportPath = Path.Combine(reportDir, "recon-uitest-layout.json");
        var pointerPath = Path.Combine(reportDir, $"latest-{BlazorAppFixture.PipelineId}.json");
        var originalPointer = File.Exists(pointerPath) ? await File.ReadAllTextAsync(pointerPath) : null;
        Directory.CreateDirectory(reportDir);
        File.Delete(pointerPath);
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new ReconcileReport
        {
            Id = "recon-uitest-layout",
            PipelineId = BlazorAppFixture.PipelineId,
            JobId = "uitest-layout",
            Entities = [new ReconcileEntityResult { Entity = longEntity, SourceRows = 4_444_444_444, DestinationRows = 0, DivergencePct = 100 }],
            MaxDivergencePct = 100,
            IsPartial = true,
        }, JsonDefaults.Options));
        try
        {
            var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl, TimezoneId = "UTC" });
            var login = await context.APIRequest.PostAsync("/auth/login", new APIRequestContextOptions
            {
                Data = JsonSerializer.Serialize(new { key = BlazorAppFixture.UiKey }),
                Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            });
            Assert.True(login.Ok, $"Login failed: HTTP {login.Status}");
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(1366, 768);
            await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
            await page.GotoInteractiveAsync("/tables");
            await page.SelectTablesPipelineAsync();

            await Assertions.Expect(page.GetByTestId($"paused-{longEntity}")).ToHaveCountAsync(1, new() { Timeout = 30000 });
            await Assertions.Expect(page.GetByTestId($"column-drift-{longEntity}")).ToHaveCountAsync(1, new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"last-data-{longEntity}")).ToHaveTextAsync(expectedDate, new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"last-data-{longEntity}")).ToHaveAttributeAsync("data-stale", "true");
            var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = longEntity });
            var divergence = row.GetByRole(AriaRole.Gridcell).Nth(4);
            await Assertions.Expect(divergence).ToContainTextAsync(culture == "es" ? "100,00%" : "100.00%");
            await Assertions.Expect(divergence.Locator("svg")).ToHaveCountAsync(1);

            var layout = await page.EvaluateAsync<string[]>("""
                () => [...document.querySelectorAll('.data-panel')].map(g =>
                    `${g.scrollWidth - g.clientWidth}|clientWidth ${g.clientWidth}, scrollWidth ${g.scrollWidth}, columnas ${getComputedStyle(g).gridTemplateColumns}`)
                """);
            Assert.NotEmpty(layout);
            Assert.All(layout, l => Assert.True(int.Parse(l.Split('|')[0]) <= 0, $"La tabla se desplaza en horizontal: {l}"));
        }
        finally
        {
            await File.WriteAllTextAsync(statePath, original);
            File.Delete(reportPath);
            if (originalPointer is null)
            {
                File.Delete(pointerPath);
            }
            else
            {
                await File.WriteAllTextAsync(pointerPath, originalPointer);
            }

            if (originalPaused is null)
            {
                File.Delete(pausedPath);
            }
            else
            {
                await File.WriteAllTextAsync(pausedPath, originalPaused);
            }
        }
    }

    // Origen local con dos snapshots; el KPI de snapshot ("2026-01-01T00.00.00Z") cabe en una línea.
    [Fact]
    public async Task Snapshot_kpi_stays_on_one_line_at_1366()
    {
        const string container = "snapkpi";
        const string connectionId = "conn-snap-kpi";
        const string pipelineId = "pipe-snap-kpi";
        const string pipelineName = "Snapshot KPI";
        var root = Path.Combine(_fx.LocalSourceRoot, container);
        Directory.CreateDirectory(Path.Combine(root, "2026-01-01T00.00.00Z"));
        Directory.CreateDirectory(Path.Combine(root, "2026-01-02T00.00.00Z"));
        Directory.CreateDirectory(Path.Combine(root, "Changelog"));
        await File.WriteAllTextAsync(Path.Combine(root, "Changelog", "changelog.info"), "2026-01-02T00.00.00Z");

        var page = await NewPageAsync(1366, 768);
        var api = page.Context.APIRequest;
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = "Snapshot KPI Local",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = container },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        try
        {
            await page.GotoInteractiveAsync("/snapshots");
            await page.GetByTestId("snapshots-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });

            var kpi = page.Locator(".kpi-value--sm").First;
            await Assertions.Expect(kpi).ToContainTextAsync("2026-01-01T00.00.00Z", new() { Timeout = 15000 });
            var lines = await kpi.EvaluateAsync<int>("e => Math.round(e.getBoundingClientRect().height / parseFloat(getComputedStyle(e).lineHeight))");
            Assert.Equal(1, lines);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
            Directory.Delete(root, recursive: true);
        }
    }

    private async Task<IPage> NewPageAsync(int width, int height)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(width, height);
        await page.GotoAsync("/culture/set?culture=en&redirectUri=%2F");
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
