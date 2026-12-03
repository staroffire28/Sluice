using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// U3: los iconos de idioma, tema y cerrar sesión llegan a 3:1 sobre la cabecera de marca (WCAG
// 1.4.11), en reposo y con el ratón encima, en claro y en oscuro. En claro eran #424242 sobre
// #0F6CBD (1,9:1).
[Collection("blazor-ui")]
public sealed class HeaderIconContrastTests
{
    // Contraste entre el relleno del icono y el primer fondo opaco del botón o sus ancestros.
    private const string ContrastJs = """
        el => {
            const parse = c => { const m = c.match(/[\d.]+/g).map(Number); return { r: m[0], g: m[1], b: m[2], a: m.length > 3 ? m[3] : 1 }; };
            const lum = ({ r, g, b }) => {
                const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); };
                return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b);
            };
            const fg = parse(getComputedStyle(el.querySelector('svg')).fill);
            let node = el, bg = null;
            while (node && !bg) {
                const c = parse(getComputedStyle(node).backgroundColor);
                if (c.a > 0) bg = c;
                node = node.parentElement;
            }
            bg ??= { r: 255, g: 255, b: 255 };
            const [hi, lo] = [lum(fg), lum(bg)].sort((a, b) => b - a);
            return (hi + 0.05) / (lo + 0.05);
        }
        """;

    private readonly BlazorAppFixture _fx;

    public HeaderIconContrastTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData(ColorScheme.Light)]
    [InlineData(ColorScheme.Dark)]
    public async Task Header_icons_have_enough_contrast(ColorScheme scheme)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = scheme });
        await page.GotoInteractiveAsync("/");

        foreach (var testId in new[] { "lang-toggle", "theme-toggle", "logout-button" })
        {
            var button = page.GetByTestId(testId);
            await AssertContrastAsync(button, $"{testId} ({scheme})");
            await button.HoverAsync();
            await AssertContrastAsync(button, $"{testId} con hover ({scheme})");
            await page.Mouse.MoveAsync(0, 300);
        }
    }

    // Los botones animan el color: se espera a que se asiente antes de medir.
    private static async Task AssertContrastAsync(ILocator button, string what)
    {
        double ratio = 0;
        for (var i = 0; i < 20 && ratio < 3; i++)
        {
            await Task.Delay(100);
            ratio = await button.EvaluateAsync<double>(ContrastJs);
        }

        Assert.True(ratio >= 3, $"{what}: contraste {ratio:0.00}:1.");
    }
}
