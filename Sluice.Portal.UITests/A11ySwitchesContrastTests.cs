using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;


namespace Sluice.Portal.UITests;

// A11Y1: los switches de Tablas y Catálogo tienen un nombre accesible por fila (SC 4.1.2), y los
// enlaces y el botón destructivo (.btn-danger) llegan a 4,5:1 de contraste también en oscuro
// (SC 1.4.3).
[Collection("blazor-ui")]
public sealed class A11ySwitchesContrastTests
{
    // Contraste WCAG entre el color del texto (el part "control" en un web component) y el
    // primer fondo opaco de sus ancestros, cruzando los shadow roots.
    private const string ContrastJs = """
        el => {
            const parse = c => { const m = c.match(/[\d.]+/g).map(Number); return { r: m[0], g: m[1], b: m[2], a: m.length > 3 ? m[3] : 1 }; };
            const lum = ({ r, g, b }) => {
                const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); };
                return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b);
            };
            const target = el.shadowRoot?.querySelector('[part~="control"]') ?? el;
            const fg = parse(getComputedStyle(target).color);
            let node = target, bg = null;
            while (node && !bg) {
                if (node.nodeType === 1) {
                    const c = parse(getComputedStyle(node).backgroundColor);
                    if (c.a > 0) bg = c;
                }
                node = node.parentNode instanceof ShadowRoot ? node.parentNode.host : node.parentNode;
            }
            bg ??= { r: 255, g: 255, b: 255 };
            const [hi, lo] = [lum(fg), lum(bg)].sort((a, b) => b - a);
            return (hi + 0.05) / (lo + 0.05);
        }
        """;

    private readonly BlazorAppFixture _fx;

    public A11ySwitchesContrastTests(BlazorAppFixture fx) => _fx = fx;

    // fluent-switch declara su rol con ElementInternals, que el motor de roles de Playwright no
    // lee: el nombre se comprueba en el árbol de accesibilidad de Chromium.
    private static async Task<bool> HasSwitchNamedAsync(IPage page, string name)
    {
        var cdp = await page.Context.NewCDPSessionAsync(page);
        var doc = await cdp.SendAsync("DOM.getDocument", new Dictionary<string, object> { ["depth"] = 0 });
        var root = doc!.Value.GetProperty("root").GetProperty("backendNodeId").GetInt32();
        var result = await cdp.SendAsync("Accessibility.queryAXTree", new Dictionary<string, object>
        {
            ["backendNodeId"] = root,
            ["accessibleName"] = name,
            ["role"] = "switch",
        });
        return result!.Value.GetProperty("nodes").GetArrayLength() > 0;
    }

    private async Task<IPage> NewPageAsync(string culture, ColorScheme scheme = ColorScheme.Light)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.EmulateMediaAsync(new() { ColorScheme = scheme });
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        return page;
    }

    [Theory]
    [InlineData("es", "Sincronizar")]
    [InlineData("en", "Sync")]
    public async Task Tables_sync_switch_is_named_after_its_table(string culture, string verb)
    {
        var page = await NewPageAsync(culture);
        await page.GotoInteractiveAsync("/tables");
        await page.SelectTablesPipelineAsync();

        var entity = BlazorAppFixture.TableNames[0];
        await Assertions.Expect(page.GetByTestId($"sync-{entity}")).ToHaveAttributeAsync("aria-label", $"{verb} {entity}", new() { Timeout = 15000 });
        Assert.True(await HasSwitchNamedAsync(page, $"{verb} {entity}"));
    }

    // Ningún pipeline sembrado tiene catálogo (sus orígenes ADLS son falsos): se crea uno sobre el
    // origen local del fixture y se borra al terminar.
    [Theory]
    [InlineData("es", "Cargar")]
    [InlineData("en", "Load")]
    public async Task Catalog_load_switch_is_named_after_its_table(string culture, string verb)
    {
        var page = await NewPageAsync(culture);
        var api = page.Context.APIRequest;
        var connectionId = $"conn-a11y-local-{culture}";
        var pipelineId = $"pipe-a11y-catalog-{culture}";
        var pipelineName = $"A11y Catalog {culture}";
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = $"A11y Local {culture}",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = "c" },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        try
        {
            await page.GotoInteractiveAsync("/catalog");
            await page.GetByTestId("catalog-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });

            var entity = BlazorAppFixture.LocalCatalogEntity;
            await Assertions.Expect(page.GetByTestId($"catalog-include-{entity}")).ToHaveAttributeAsync("aria-label", $"{verb} {entity}", new() { Timeout = 30000 });
            Assert.True(await HasSwitchNamedAsync(page, $"{verb} {entity}"));
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
        }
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


    // Los textos en rojo de error (nivel de evento, estado del nodo del flujo, chips) también
    // llegan a 4,5:1 en los dos temas.
    [Theory]
    [InlineData(ColorScheme.Dark)]
    [InlineData(ColorScheme.Light)]
    public async Task Danger_texts_have_enough_contrast(ColorScheme scheme)
    {
        var page = await NewPageAsync("es", scheme);
        await page.GotoInteractiveAsync($"/jobs/{BlazorAppFixture.ErrorJobId}");
        await page.GetByTestId("timeline").WaitForAsync(new() { Timeout = 15000 });
        var groups = page.Locator("[data-testid^='timeline-group-']");
        for (var i = 0; i < await groups.CountAsync(); i++)
        {
            var group = groups.Nth(i);
            if (await group.GetAttributeAsync("aria-expanded") == "false")
            {
                await group.ClickAsync();
                await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "true");
            }
        }

        var texts = page.Locator(".jd-lvl--error, .jfc-node--error .jfc-node__state, .jfc-chip--error, .jfc-node__failed, .dash-bad");
        var count = await texts.CountAsync();
        Assert.True(count > 0, "no danger texts on the page");
        for (var i = 0; i < count; i++)
        {
            var ratio = await texts.Nth(i).EvaluateAsync<double>(ContrastJs);
            Assert.True(ratio >= 4.5, $"danger text #{i} contrast {ratio:F2} ({scheme})");
        }
    }

    [Theory]
    [InlineData(ColorScheme.Dark)]
    [InlineData(ColorScheme.Light)]
    public async Task Links_and_danger_buttons_have_enough_contrast(ColorScheme scheme)
    {
        var page = await NewPageAsync("es", scheme);

        // Enlace sin estilo propio: solo le aplica la regla "a" de app.css.
        await page.GotoInteractiveAsync("/Error");

        var link = page.GetByRole(AriaRole.Link, new() { Name = "Volver al inicio" });
        await Assertions.Expect(link).ToBeVisibleAsync();
        var linkRatio = await link.EvaluateAsync<double>(ContrastJs);
        Assert.True(linkRatio >= 4.5, $"link contrast {linkRatio:F2} ({scheme})");

        await page.GotoInteractiveAsync($"/jobs/{BlazorAppFixture.LiveIngestJobId}");
        var cancel = page.GetByTestId("cancel-job");
        await Assertions.Expect(cancel).ToBeVisibleAsync(new() { Timeout = 15000 });
        var ratio = await cancel.EvaluateAsync<double>(ContrastJs);
        Assert.True(ratio >= 4.5, $".btn-danger contrast {ratio:F2} ({scheme})");
    }
}
