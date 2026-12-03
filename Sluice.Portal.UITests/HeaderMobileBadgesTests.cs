using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// U2: con la cabecera del peor caso sin clave (insignias de acceso abierto y demo, sin botón de
// cerrar sesión; la fixture usa clave y no es demo, así que se recrea en el DOM), los botones de
// idioma y tema siguen dentro de un móvil de 390px y del ancho de reflow de WCAG (320px), la
// insignia de estado no se recorta y la página no se desplaza en horizontal. Con clave, el botón
// de cerrar sesión lo comprueba HeaderLayoutTests.
[Collection("blazor-ui")]
public sealed class HeaderMobileBadgesTests
{
    private readonly BlazorAppFixture _fx;

    public HeaderMobileBadgesTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData(390)]
    [InlineData(320)]
    public async Task Header_buttons_fit_a_phone_with_every_badge(int phoneWidth)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(phoneWidth, 844);
        await page.GotoAsync("/culture/set?culture=es&redirectUri=%2F");
        await page.GotoInteractiveAsync("/");

        // Lo que pinta MainLayout sin clave y en modo demo.
        await page.EvaluateAsync(@"() => {
            document.querySelector('[data-testid=logout-button]').closest('form').remove();
            const pill = document.getElementById('health-pill');
            const open = document.createElement('span');
            open.className = 'open-access-badge';
            open.textContent = 'Acceso abierto';
            const demo = document.createElement('span');
            demo.className = 'open-access-badge demo-badge';
            demo.textContent = 'Demo';
            pill.after(open, demo);
        }");

        foreach (var testId in new[] { "lang-toggle", "theme-toggle" })
        {
            var box = await page.GetByTestId(testId).BoundingBoxAsync();
            Assert.NotNull(box);
            Assert.True(box.X + box.Width <= phoneWidth, $"{testId} acaba en {box.X + box.Width}px.");
        }

        var pill = await page.Locator("#health-pill").BoundingBoxAsync();
        Assert.NotNull(pill);
        Assert.True(pill.Height <= 24, $"La insignia de estado ocupa {pill.Height}px de alto (texto partido).");
        Assert.True(await page.EvaluateAsync<bool>("() => { const p = document.getElementById('health-pill'); return p.scrollWidth <= p.clientWidth; }"), "La insignia de estado recorta su texto.");
        Assert.True(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= window.innerWidth"), "La página se desplaza en horizontal.");
        await Assertions.Expect(page.Locator(".open-access-badge").First).ToBeVisibleAsync();
    }
}
