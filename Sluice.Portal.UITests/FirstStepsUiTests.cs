using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Primeros pasos: la prueba de un origen sin guardarlo, y la lista guiada del Panel (que el fixture,
// con tablas ya cargadas, no debe mostrar).
[Collection("blazor-ui")]
public sealed class FirstStepsUiTests
{
    private readonly BlazorAppFixture _fx;

    public FirstStepsUiTests(BlazorAppFixture fx) => _fx = fx;

    private async Task<IPage> NewPageAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        return await context.NewPageAsync();
    }

    [Fact]
    public async Task Dashboard_with_loaded_tables_hides_the_first_steps()
    {
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/");

        await Assertions.Expect(page.GetByTestId("dashboard-stats")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await Assertions.Expect(page.GetByTestId("first-steps")).ToHaveCountAsync(0);
    }

    // Probar desde el formulario muestra el resultado (aquí un error: la cuenta no existe) y no
    // guarda la conexión.
    [Fact]
    public async Task Testing_a_source_from_the_form_shows_the_result_without_saving_it()
    {
        const string name = "Draft Probe Source";
        var page = await NewPageAsync();
        await page.GotoInteractiveAsync("/sources");
        await page.GetByTestId("add-source").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await page.GetByTestId("src-name").Locator("input").FillAsync(name, new LocatorFillOptions { Timeout = 10000 });
        await page.GetByTestId("src-account").Locator("input").FillAsync("uitestbogus-draft");
        await page.GetByTestId("src-container").Locator("input").FillAsync("c");

        await page.GetByTestId("src-test-draft").ClickAsync();

        await Assertions.Expect(page.GetByTestId("src-test-result")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 60000 });
        await page.GetByTestId("src-cancel").ClickAsync();
        await Assertions.Expect(page.GetByText(name)).ToHaveCountAsync(0);
        await page.AssertNoBlazorErrorsAsync();
    }
}
