using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;

namespace Sluice.Portal.UITests;

// U1: al cambiar de pipeline en Catálogo y Snapshots, lo del pipeline anterior no sigue en pantalla
// (ni accionable contra el nuevo) mientras se lee el lago: sale el indicador de carga. El estado
// final es el mismo con y sin el arreglo, así que un MutationObserver instalado antes del cambio
// registra cada render intermedio: ninguno puede mostrar el pipeline nuevo con filas del anterior, y
// alguno tiene que mostrar "cargando". La carga local solo cede el hilo al leer Changelog (por eso
// los destinos lo tienen); Parquet no tiene ningún camino local que ceda y se prueba a nivel de
// componente en ParquetPipelineSwitchTests. No mide cuánto dura la carga con ADLS real.
[Collection("blazor-ui")]
public sealed class PipelineSwitchClearsRowsUiTests
{
    // marker: elemento con data-pipeline (null si la página no lo tiene); stale: fila del pipeline anterior.
    private const string ObserveJs = """
        args => {
            window.__switch = { stale: false, loading: false };
            const check = () => {
                const marker = args.marker ? document.querySelector(args.marker) : null;
                if (marker && marker.getAttribute('data-pipeline') === args.target && document.querySelector(args.stale)) {
                    window.__switch.stale = true;
                }
                if (document.querySelector('.page-stack fluent-spinner')) {
                    window.__switch.loading = true;
                }
            };
            new MutationObserver(check).observe(document.body, { subtree: true, childList: true, attributes: true, characterData: true });
        }
        """;

    private readonly BlazorAppFixture _fx;

    public PipelineSwitchClearsRowsUiTests(BlazorAppFixture fx) => _fx = fx;

    // El destino tiene Changelog: leerlo es lo que hace ceder el hilo a la carga local (sin él, el
    // listado termina antes del primer render y no hay estado intermedio que ver).
    [Fact]
    public async Task Catalog_does_not_keep_the_previous_pipeline_tables_while_loading()
    {
        var page = await NewPageAsync();
        var api = page.Context.APIRequest;
        var (a, b) = ("u1cata", "u1catb");
        await CreateLocalPipelineAsync(api, a, entity: "u1switcha");
        CreateSnapshots(b, "2026-04-01T00.00.00Z", "2026-04-02T00.00.00Z");
        await CreateLocalPipelineAsync(api, b, entity: "u1switchb");
        try
        {
            await page.GotoInteractiveAsync($"/catalog?pipeline=pipe-{a}");
            await Assertions.Expect(page.GetByTestId("catalog-include-u1switcha")).ToBeVisibleAsync(new() { Timeout = 30000 });

            await ObserveAsync(page, "[data-testid='catalog-page']", $"pipe-{b}", "[data-testid='catalog-include-u1switcha']");
            await SelectAsync(page, "catalog-pipeline", PipelineName(b));

            await Assertions.Expect(page.GetByTestId("catalog-include-u1switchb")).ToBeVisibleAsync(new() { Timeout = 30000 });
            await AssertNoStaleRenderAsync(page);
        }
        finally
        {
            await DeleteLocalPipelineAsync(api, a);
            await DeleteLocalPipelineAsync(api, b);
        }
    }

    // Snapshots no tiene data-pipeline: sin el arreglo, el render del cambio no toca el DOM y los
    // KPI del anterior siguen hasta que llega el catálogo nuevo; con él, sale "cargando".
    [Fact]
    public async Task Snapshots_shows_loading_instead_of_the_previous_pipeline_kpis()
    {
        var page = await NewPageAsync();
        var api = page.Context.APIRequest;
        var (a, b) = ("u1snapa", "u1snapb");
        CreateSnapshots(a, "2026-02-01T00.00.00Z", "2026-02-02T00.00.00Z");
        CreateSnapshots(b, "2026-03-01T00.00.00Z", "2026-03-02T00.00.00Z");
        await CreateLocalPipelineAsync(api, a, entity: null);
        await CreateLocalPipelineAsync(api, b, entity: null);
        try
        {
            await page.GotoInteractiveAsync("/snapshots");
            await SelectAsync(page, "snapshots-pipeline", PipelineName(a));
            var kpi = page.Locator(".kpi-value--sm").First;
            await Assertions.Expect(kpi).ToContainTextAsync("2026-02-01T00.00.00Z", new() { Timeout = 30000 });

            await ObserveAsync(page, marker: null, target: null, stale: null);
            await SelectAsync(page, "snapshots-pipeline", PipelineName(b));

            await Assertions.Expect(kpi).ToContainTextAsync("2026-03-01T00.00.00Z", new() { Timeout = 30000 });
            Assert.True(await page.EvaluateAsync<bool>("() => window.__switch.loading"), "no loading state after switching pipeline");
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await DeleteLocalPipelineAsync(api, a);
            await DeleteLocalPipelineAsync(api, b);
        }
    }

    private async Task<IPage> NewPageAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        return await context.NewPageAsync();
    }

    private static Task ObserveAsync(IPage page, string? marker, string? target, string? stale) =>
        page.EvaluateAsync(ObserveJs, new { marker, target, stale });

    private static async Task SelectAsync(IPage page, string testId, string name)
    {
        await page.GetByTestId(testId).ClickAsync(new() { Timeout = 15000 });
        await page.FluentOption(name).ClickAsync(new() { Timeout = 15000 });
    }

    private static async Task AssertNoStaleRenderAsync(IPage page)
    {
        Assert.False(await page.EvaluateAsync<bool>("() => window.__switch.stale"), "a render showed the new pipeline with the previous one's rows");
        Assert.True(await page.EvaluateAsync<bool>("() => window.__switch.loading"), "no loading state after switching pipeline");
        await page.AssertNoBlazorErrorsAsync();
    }

    private static string PipelineName(string name) => $"U1 {name}";

    // Origen local sobre su propia carpeta (contenedor = name); con entity, el catálogo tiene esa tabla.
    private async Task CreateLocalPipelineAsync(IAPIRequestContext api, string name, string? entity)
    {
        var root = Path.Combine(_fx.LocalSourceRoot, name);
        Directory.CreateDirectory(root);
        if (entity is not null)
        {
            var cdm = Path.Combine(root, "Microsoft.Athena.TrickleFeedService");
            Directory.CreateDirectory(cdm);
            await File.WriteAllTextAsync(Path.Combine(cdm, entity + "-model.json"), "{}");
        }

        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = $"conn-{name}",
            Name = $"U1 Local {name}",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = name },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = $"pipe-{name}", Name = PipelineName(name), SourceId = $"conn-{name}", DestinationId = "conn-dst-ui", Enabled = false });
    }

    private async Task DeleteLocalPipelineAsync(IAPIRequestContext api, string name)
    {
        await api.DeleteAsync($"/api/pipelines/pipe-{name}?wipe=false");
        await api.DeleteAsync($"/api/connections/conn-{name}");
        var root = Path.Combine(_fx.LocalSourceRoot, name);
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Dos snapshots, como en DesignLayoutUiTests: el KPI "asentado" es el primero.
    private void CreateSnapshots(string name, string settled, string current)
    {
        var root = Path.Combine(_fx.LocalSourceRoot, name);
        Directory.CreateDirectory(Path.Combine(root, settled));
        Directory.CreateDirectory(Path.Combine(root, current));
        Directory.CreateDirectory(Path.Combine(root, "Changelog"));
        File.WriteAllText(Path.Combine(root, "Changelog", "changelog.info"), current);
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
