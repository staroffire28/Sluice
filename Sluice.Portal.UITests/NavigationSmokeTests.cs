using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Smoke de navegación: cada ruta del portal carga, renderiza su PageHeader y NO muestra
// el error-UI de Blazor (#blazor-error-ui). Cubre todas las páginas navegables, incluidas
// las que tocan ADLS/SQL con credenciales bogus (deben degradar con gracia, no crashear).
[Collection("blazor-ui")]
public sealed class NavigationSmokeTests
{
    private readonly BlazorAppFixture _fx;

    public NavigationSmokeTests(BlazorAppFixture fx) => _fx = fx;

    public static IEnumerable<object[]> Routes() => new[]
    {
        new object[] { "/" },
        new object[] { "/jobs" },
        new object[] { "/tables" },
        new object[] { "/sources" },
        new object[] { "/destinations" },
        new object[] { "/pipelines" },
        new object[] { "/snapshots" },
        new object[] { "/reconcile" },
        new object[] { "/parquet" },
        new object[] { "/analytics" },
        new object[] { "/logs" },
        new object[] { "/settings" },
        new object[] { "/ayuda" },
        new object[] { "/ayuda/introduction" },
        new object[] { "/catalog" },
    };

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Route_RendersWithoutBlazorError(string route)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();

        // Se espera al circuito interactivo, no un margen fijo: las cargas async de la página
        // (ADLS/SQL bogus) corren en él y, si fallan, pintan ahí el error-UI.
        await page.GotoInteractiveAsync(route);

        // La cabecera de página aparece cuando el contenido (no solo el layout) renderizó.
        await Assertions.Expect(page.GetByTestId("page-header").First)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    // El detalle de job (ruta parametrizada) también renderiza sin error.
    [Fact]
    public async Task JobDetailRoute_Renders()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoInteractiveAsync($"/jobs/{BlazorAppFixture.ErrorJobId}");
        await Assertions.Expect(page.GetByText(BlazorAppFixture.ErrorJobId).First)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    // El análisis de crecimiento por tabla (ruta con 2 parámetros) renderiza sin error, tanto
    // para una entidad conocida como para una inexistente (debe degradar con gracia, no
    // crashear — GetTableGrowth devuelve un reporte vacío, no lanza).
    [Theory]
    [InlineData("account")]
    [InlineData("entidad-inexistente")]
    public async Task TableGrowthRoute_Renders(string entity)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoInteractiveAsync($"/tables/{BlazorAppFixture.PipelineId}/{entity}/analytics");
        await Assertions.Expect(page.GetByTestId("page-header").First)
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    // La analítica de una tabla carga una sola vez, con el circuito ya conectado (el prerender
    // muestra "cargando"): la carga tiene que llegar y pintar los indicadores, no quedarse en el spinner.
    [Fact]
    public async Task TableGrowthRoute_LoadsItsIndicators()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoInteractiveAsync($"/tables/{BlazorAppFixture.PipelineId}/account/analytics");
        await Assertions.Expect(page.Locator(".kpi-value")).ToHaveCountAsync(2, new() { Timeout = 15000 });
        await Assertions.Expect(page.Locator(".kpi-value").First).ToBeVisibleAsync();
        await page.AssertNoBlazorErrorsAsync();
    }
}
