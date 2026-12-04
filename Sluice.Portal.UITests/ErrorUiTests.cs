using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Barra de error de Blazor (#blazor-error-ui) y página /Error: en el idioma elegido, la barra se
// anuncia (role="alert") y sus botones tienen nombre y se alcanzan con el teclado.
[Collection("blazor-ui")]
public sealed class ErrorUiTests
{
    private readonly BlazorAppFixture _fx;

    public ErrorUiTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es", "Se ha producido un error inesperado", "Recargar", "Cerrar")]
    [InlineData("en", "An unexpected error has occurred", "Reload", "Close")]
    public async Task Error_bar_is_localized_and_accessible_in_the_app(string culture, string message, string reload, string close)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        await page.GotoInteractiveAsync("/");

        await AssertErrorBarAsync(page, message, reload, close);
    }

    // En el login la barra es HTML estático: el cierre lo atiende app-ui.js y se prueba con el
    // teclado. En la app el layout interactivo la vuelve a pintar y el cierre lo engancha
    // blazor.web.js al mostrar un error real, que aquí se simula.
    [Theory]
    [InlineData("es", "Se ha producido un error inesperado", "Recargar", "Cerrar")]
    [InlineData("en", "An unexpected error has occurred", "Reload", "Close")]
    public async Task Error_bar_is_localized_and_accessible_on_the_login(string culture, string message, string reload, string close)
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl });
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2Flogin");

        await AssertErrorBarAsync(page, message, reload, close);
        await page.Keyboard.PressAsync("Enter");
        await Assertions.Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
    }

    [Theory]
    [InlineData("es", "No se pudo procesar la petición.", "Volver al inicio")]
    [InlineData("en", "The request could not be processed.", "Back to home")]
    public async Task Error_page_is_localized_and_minimal(string culture, string message, string home)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2FError");

        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Level = 1, Name = "Error" })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Alert).Filter(new() { HasText = message })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = home })).ToBeVisibleAsync();
        await Assertions.Expect(page.GetByText("Development")).ToHaveCountAsync(0);
    }

    private static async Task AssertErrorBarAsync(IPage page, string message, string reload, string close)
    {
        var bar = page.Locator("#blazor-error-ui");
        await Assertions.Expect(bar).ToBeHiddenAsync();
        await Assertions.Expect(bar).ToHaveAttributeAsync("role", "alert");

        // Se muestra como lo hace blazor.web.js ante un error no controlado.
        await bar.EvaluateAsync("e => e.style.display = 'block'");
        await Assertions.Expect(bar).ToContainTextAsync(message);

        var reloadButton = bar.GetByRole(AriaRole.Button, new() { Name = reload, Exact = true });
        var closeButton = bar.GetByRole(AriaRole.Button, new() { Name = close, Exact = true });
        await Assertions.Expect(reloadButton).ToBeVisibleAsync();
        await closeButton.FocusAsync();
        await Assertions.Expect(closeButton).ToBeFocusedAsync();
    }
}
