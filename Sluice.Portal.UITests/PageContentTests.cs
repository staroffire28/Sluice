using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Verifica que cada página carga y BINDEA sus datos sembrados (no solo que renderiza el
// layout). Aserciones de lectura por texto; solo Tables interactúa (elige el pipeline en el
// FluentSelect), así que navega con GotoInteractiveAsync.
[Collection("blazor-ui")]
public sealed class PageContentTests
{
    private readonly BlazorAppFixture _fx;

    public PageContentTests(BlazorAppFixture fx) => _fx = fx;

    private async Task<IPage> NewPageAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        return await context.NewPageAsync();
    }

    private static LocatorAssertionsToBeVisibleOptions Slow => new() { Timeout = 30000 };

    [Fact]
    public async Task Jobs_ListsSeededJobs()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/jobs");
        await Assertions.Expect(page.GetByText(BlazorAppFixture.ErrorJobId).First).ToBeVisibleAsync(Slow);
        await Assertions.Expect(page.GetByText(BlazorAppFixture.OkJobId).First).ToBeVisibleAsync(Slow);
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Tables_ShowsSeededTables()
    {
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/tables");
        await page.SelectTablesPipelineAsync();
        await Assertions.Expect(page.GetByText(BlazorAppFixture.TableNames[0]).First).ToBeVisibleAsync(Slow);
        await Assertions.Expect(page.GetByText(BlazorAppFixture.TableNames[1]).First).ToBeVisibleAsync(Slow);
        await page.AssertNoBlazorErrorsAsync();
    }

    // "Último dato": se resalta la tabla sin datos nuevos desde hace más días que el ajuste (7).
    [Fact]
    public async Task Tables_FlagsATableWithoutRecentData()
    {
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/tables");
        await page.SelectTablesPipelineAsync();
        await Assertions.Expect(page.GetByTestId($"last-data-{BlazorAppFixture.TableNames[1]}")).ToHaveAttributeAsync("data-stale", "true", new() { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId($"last-data-{BlazorAppFixture.TableNames[0]}")).ToHaveAttributeAsync("data-stale", "false");
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Sources_ShowsSeededConnection()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/sources");
        await Assertions.Expect(page.GetByText("UI Source").First).ToBeVisibleAsync(Slow);
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Destinations_ShowsSeededConnection()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/destinations");
        await Assertions.Expect(page.GetByText("UI Dest").First).ToBeVisibleAsync(Slow);
        await Assertions.Expect(page.GetByText("SQL Server 2022").First).ToBeVisibleAsync(Slow);
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Pipelines_ShowsSeededPipeline()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/pipelines");
        await Assertions.Expect(page.GetByText("UI Pipeline").First).ToBeVisibleAsync(Slow);
        await page.AssertNoBlazorErrorsAsync();
    }

    // Origen y destino se leen por su nombre; el id solo queda en el tooltip.
    [Fact]
    public async Task Pipelines_ShowsConnectionNamesNotIds()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/pipelines");
        var source = page.GetByTestId($"source-{BlazorAppFixture.PipelineId}");
        var destination = page.GetByTestId($"dest-{BlazorAppFixture.PipelineId}");
        await Assertions.Expect(source).ToHaveTextAsync("UI Source", new() { Timeout = 30000 });
        await Assertions.Expect(source).ToHaveAttributeAsync("title", "conn-src-ui");
        await Assertions.Expect(destination).ToHaveTextAsync("UI Dest");
        await Assertions.Expect(destination).ToHaveAttributeAsync("title", "conn-dst-ui");
        await page.AssertNoBlazorErrorsAsync();
    }

    // La columna Pipeline de Jobs muestra el nombre del pipeline, no su id.
    [Fact]
    public async Task Jobs_ShowsPipelineNameNotId()
    {
        var page = await NewPageAsync();
        await page.GotoAsync("/jobs");
        var cell = page.GetByTestId($"job-pipeline-{BlazorAppFixture.OkJobId}");
        await Assertions.Expect(cell).ToHaveTextAsync("UI Pipeline", new() { Timeout = 30000 });
        await Assertions.Expect(cell).ToHaveAttributeAsync("title", BlazorAppFixture.PipelineId);
        await page.AssertNoBlazorErrorsAsync();
    }
}
