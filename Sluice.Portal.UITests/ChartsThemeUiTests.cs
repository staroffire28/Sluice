using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Diseño: en oscuro las gráficas de Apex usan el fondo y la letra de la página (antes, su propio
// gris y otra fuente), y los ejes de cantidades no llevan decimales.
[Collection("blazor-ui")]
public sealed class ChartsThemeUiTests
{
    private readonly BlazorAppFixture _fx;

    public ChartsThemeUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Charts_follow_the_dark_theme_and_count_axes_are_whole_numbers()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Dark });
        await page.GotoAsync("/culture/set?culture=en&redirectUri=%2F");
        await page.GotoInteractiveAsync("/analytics");

        var queue = page.Locator(".apexcharts-canvas").Filter(new LocatorFilterOptions { HasText = "Queue by stage" });
        await Assertions.Expect(queue).ToBeVisibleAsync(new() { Timeout = 15000 });
        // El tema oscuro llega tras el primer render: se espera a que la gráfica se monte en oscuro.
        await Assertions.Expect(page.Locator(".apexcharts-canvas.apexcharts-theme-dark").First).ToBeVisibleAsync(new() { Timeout = 15000 });

        var backgrounds = await page.Locator(".apexcharts-canvas svg.apexcharts-svg").EvaluateAllAsync<string[]>("els => els.map(e => getComputedStyle(e).backgroundColor)");
        Assert.NotEmpty(backgrounds);
        Assert.All(backgrounds, bg => Assert.Equal("rgba(0, 0, 0, 0)", bg));

        var fonts = await page.EvaluateAsync<string[]>("""
            () => [getComputedStyle(document.body).fontFamily,
                   getComputedStyle(document.querySelector('.apexcharts-title-text')).fontFamily]
            """);
        Assert.Equal(fonts[0], fonts[1]);

        var queueLabels = await queue.Locator(".apexcharts-yaxis-label").AllTextContentsAsync();
        Assert.NotEmpty(queueLabels);
        Assert.All(queueLabels, l => Assert.Matches(new Regex(@"^\d+$"), l.Trim()));
        Assert.Equal(queueLabels.Count, queueLabels.Distinct().Count());
        await page.AssertNoBlazorErrorsAsync();
    }
}
