using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Animación de las compuertas en el panel de marca de /login (wwwroot/sluice-flow.js).
[Collection("blazor-ui")]
public sealed class LoginFlowTests
{
    private const string Canvas = "canvas.landing__flow";

    private readonly BlazorAppFixture _fx;

    public LoginFlowTests(BlazorAppFixture fx) => _fx = fx;

    // El script marca el canvas al engancharse, y solo draw() le da el tamaño en píxeles del
    // panel (sin pintar se queda en los 300px por defecto). Encima, el formulario sigue usable:
    // el clic de Playwright falla si otro elemento recibe el puntero. Con la clave buena, para no
    // sumar fallos al freno de intentos (LoginThrottle) que comparte toda la colección.
    [Fact]
    public async Task Flow_runs_behind_the_hero_and_the_form_stays_usable()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl });
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/login");

        var canvas = page.Locator(Canvas);
        await Assertions.Expect(canvas).ToHaveAttributeAsync("data-sluice-flow", "running");
        await Assertions.Expect(canvas).ToBeVisibleAsync();
        await AssertDrawnAsync(page);

        await page.GetByTestId("login-api-key").FillAsync(BlazorAppFixture.UiKey);
        await page.GetByTestId("login-submit").ClickAsync();
        await Assertions.Expect(page).Not.ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/login"));
    }

    [Fact]
    public async Task Flow_is_hidden_on_a_phone()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl });
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync("/login");

        await Assertions.Expect(page.Locator(Canvas)).ToBeHiddenAsync();
    }

    // Sin sesión, /_blazor responde 401 y blazor.web.js lo registra como error (también antes de
    // la animación): esos se descartan, el resto de la consola debe quedar limpia.
    [Fact]
    public async Task Flow_leaves_the_console_clean()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl });
        var page = await context.NewPageAsync();
        var errors = new List<string>();
        static bool FromCircuit(string text) => text.Contains("/_blazor") || text.Contains("/_framework/blazor.web.js");
        page.Console += (_, message) =>
        {
            if (message.Type == "error" && !FromCircuit(message.Location))
            {
                errors.Add(message.Location + " :: " + message.Text);
            }
        };
        page.PageError += (_, error) =>
        {
            if (!FromCircuit(error))
            {
                errors.Add(error);
            }
        };
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/login");

        await AssertDrawnAsync(page);
        await page.WaitForTimeoutAsync(1000);

        Assert.True(errors.Count == 0, string.Join("\n", errors));
    }

    // Con prefers-reduced-motion se pinta un único fotograma quieto.
    [Fact]
    public async Task Flow_is_still_with_reduced_motion()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = _fx.BaseUrl,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/login");
        await AssertDrawnAsync(page);

        var canvas = page.Locator(Canvas);
        var first = await canvas.ScreenshotAsync();
        await page.WaitForTimeoutAsync(1000);
        var second = await canvas.ScreenshotAsync();

        Assert.Equal(first, second);
    }

    // Oculto por debajo de 768px, el IntersectionObserver lo da por fuera de vista: volver a la
    // pestaña no debe arrancar el bucle (antes visibilitychange pisaba ese estado).
    [Fact]
    public async Task Flow_stays_stopped_on_a_phone_after_the_tab_comes_back()
    {
        var page = await NewCountingPageAsync(await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl }));
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync("/login");
        await Assertions.Expect(page.Locator(Canvas)).ToHaveAttributeAsync("data-sluice-flow", "running");

        await SetVisibilityAsync(page, "hidden");
        await SetVisibilityAsync(page, "visible");

        Assert.Equal(0, await DrawsDuringAsync(page, 1000));
    }

    // El sincronizado del DOM de Blazor devuelve el atributo a "" y de paso cambia otros nodos (lo
    // que vuelve a lanzar el escaneo): no debe engancharse otra vez, un segundo bucle sobre el
    // mismo canvas dobla los fotogramas.
    [Fact]
    public async Task Resetting_the_marker_does_not_start_a_second_loop()
    {
        var page = await NewCountingPageAsync(await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl }));
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync("/login");
        await AssertDrawnAsync(page);
        var before = await LoopsDuringAsync(page, 1000);

        await page.EvaluateAsync($$"""
            () => {
                document.querySelector('{{Canvas}}').setAttribute('data-sluice-flow', '');
                document.body.appendChild(document.createElement('div'));
            }
            """);
        await page.WaitForTimeoutAsync(200);

        Assert.Equal(before, await LoopsDuringAsync(page, 1000));
    }

    // Con sesión, /login se pinta dentro del circuito: al salir de la página se suelta el
    // contexto WebGL del canvas anterior y solo queda un bucle en marcha.
    [Fact]
    public async Task Leaving_login_releases_the_flow()
    {
        var page = await NewCountingPageAsync(await _fx.NewAuthenticatedContextAsync());
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoInteractiveAsync("/");

        await page.EvaluateAsync("() => Blazor.navigateTo('/login')");
        await AssertDrawnAsync(page);
        var before = await page.EvaluateAsync<int>("() => window.__flow.contexts.length");
        var loops = await LoopsDuringAsync(page, 1000);

        await page.EvaluateAsync("() => Blazor.navigateTo('/')");
        await Assertions.Expect(page.Locator(Canvas)).ToHaveCountAsync(0);
        await page.EvaluateAsync("() => Blazor.navigateTo('/login')");
        await AssertDrawnAsync(page);

        Assert.Equal(before + 1, await page.EvaluateAsync<int>("() => window.__flow.contexts.length"));
        Assert.True(await page.EvaluateAsync<bool>(
            "() => window.__flow.contexts.slice(0, -1).every(gl => gl.isContextLost())"));
        Assert.Equal(loops, await LoopsDuringAsync(page, 1000));
    }

    // Cuenta los fotogramas dibujados (drawArrays), los contextos WebGL2 creados y las funciones
    // distintas que piden fotograma (cada bucle de la animación es una).
    private static async Task<IPage> NewCountingPageAsync(IBrowserContext context)
    {
        await context.AddInitScriptAsync("""
            window.__flow = { draws: 0, contexts: [], callbacks: new Set() };
            const requestFrame = window.requestAnimationFrame;
            window.requestAnimationFrame = function (callback) {
                window.__flow.callbacks.add(callback);
                return requestFrame.call(window, callback);
            };
            const drawArrays = WebGL2RenderingContext.prototype.drawArrays;
            WebGL2RenderingContext.prototype.drawArrays = function (...args) {
                window.__flow.draws++;
                return drawArrays.apply(this, args);
            };
            const getContext = HTMLCanvasElement.prototype.getContext;
            HTMLCanvasElement.prototype.getContext = function (type, ...args) {
                const gl = getContext.call(this, type, ...args);
                if (type === 'webgl2' && gl && !window.__flow.contexts.includes(gl)) {
                    window.__flow.contexts.push(gl);
                }
                return gl;
            };
            """);
        return await context.NewPageAsync();
    }

    private static async Task<int> DrawsDuringAsync(IPage page, int milliseconds)
    {
        var start = await page.EvaluateAsync<int>("() => window.__flow.draws");
        await page.WaitForTimeoutAsync(milliseconds);
        return await page.EvaluateAsync<int>("() => window.__flow.draws") - start;
    }

    private static async Task<int> LoopsDuringAsync(IPage page, int milliseconds)
    {
        await page.EvaluateAsync("() => window.__flow.callbacks.clear()");
        await page.WaitForTimeoutAsync(milliseconds);
        return await page.EvaluateAsync<int>("() => window.__flow.callbacks.size");
    }

    // Playwright no cambia de pestaña en headless: se simula el estado y su evento.
    private static Task SetVisibilityAsync(IPage page, string state) =>
        page.EvaluateAsync($$"""
            () => {
                Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => '{{state}}' });
                document.dispatchEvent(new Event('visibilitychange'));
            }
            """);

    private static async Task AssertDrawnAsync(IPage page) =>
        await page.WaitForFunctionAsync(
            $"() => {{ const c = document.querySelector('{Canvas}'); return c && c.clientWidth > 300 && c.width >= c.clientWidth; }}");
}
