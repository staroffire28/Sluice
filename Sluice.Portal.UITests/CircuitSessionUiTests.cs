using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Un circuito de Blazor vive lo que su websocket: la cookie solo se mira al abrirlo. Cerrar sesión
// en otra pestaña (o dispositivo) debe cortar también los circuitos ya abiertos con esa sesión.
// Cerrar sesión revoca TODAS las sesiones del portal compartido: ningún test conserva un contexto
// entre tests (cada uno inicia sesión de nuevo), así que no afecta al resto de la colección.
[Collection("blazor-ui")]
public sealed class CircuitSessionUiTests
{
    private readonly BlazorAppFixture _fx;

    public CircuitSessionUiTests(BlazorAppFixture fx) => _fx = fx;

    // Dos contextos con la misma cookie: A cierra sesión y B, con el diálogo de "dejar en cola" ya
    // abierto, pulsa Queue. B acaba en /login y la cola no se escribe.
    [Fact]
    public async Task Logging_out_elsewhere_stops_an_open_circuit_before_its_next_action()
    {
        var queueFile = Path.Combine(_fx.DataDir, BlazorAppFixture.QueuePipelineId, "state", "queued_run.json");
        var (a, b) = await NewSharedSessionAsync();

        var pageB = await b.NewPageAsync();
        await pageB.SetViewportSizeAsync(1440, 900);
        await pageB.GotoInteractiveAsync("/pipelines");
        await pageB.GetByTestId($"actions-{BlazorAppFixture.QueuePipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
        await pageB.GetByTestId($"run-{BlazorAppFixture.QueuePipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
        var queue = pageB.DialogButton("Queue");
        await queue.WaitForAsync(new LocatorWaitForOptions { Timeout = 15000 });

        await LogOutAsync(a);

        // Si un refresco con temporizador ya hubiera llevado a B al login, el botón ya no está:
        // también vale (lo que importa es que la acción no se ejecute).
        try
        {
            await queue.ClickAsync(new LocatorClickOptions { Timeout = 5000 });
        }
        catch (Exception ex) when (ex is PlaywrightException or TimeoutException)
        {
        }

        await Assertions.Expect(pageB).ToHaveURLAsync(
            new System.Text.RegularExpressions.Regex("/login"),
            new PageAssertionsToHaveURLOptions { Timeout = 10000 });
        await Assertions.Expect(pageB.GetByTestId("login-api-key")).ToBeVisibleAsync();
        Assert.False(File.Exists(queueFile));
    }

    // Sin tocar nada: el Panel se refresca solo con un temporizador del servidor (cada 3 s con los
    // jobs en curso sembrados). El navegador confirma cada render, esa confirmación es actividad
    // entrante del circuito y la pestaña acaba en /login sin ninguna acción del usuario.
    [Fact]
    public async Task An_idle_dashboard_ends_at_login_after_logging_out_elsewhere()
    {
        var (a, b) = await NewSharedSessionAsync();
        var pageB = await b.NewPageAsync();
        await pageB.SetViewportSizeAsync(1440, 900);
        await pageB.GotoInteractiveAsync("/");

        await LogOutAsync(a);

        await Assertions.Expect(pageB).ToHaveURLAsync(
            new System.Text.RegularExpressions.Regex("/login"),
            new PageAssertionsToHaveURLOptions { Timeout = 20000 });
    }

    // El token de sesión llega al circuito como parámetro del componente raíz: ese parámetro viaja
    // cifrado en el marcador de Blazor de la página, nunca la cookie en claro (es HttpOnly).
    [Fact]
    public async Task The_page_does_not_carry_the_session_cookie_in_clear()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var token = (await context.CookiesAsync()).Single(c => c.Name == "sluice_session").Value;

        var html = await (await context.APIRequest.GetAsync("/pipelines")).TextAsync();

        Assert.Contains("Blazor:", html);
        Assert.DoesNotContain(token, html);
        Assert.DoesNotContain(token.Split('.')[2], html);
    }

    // Dos contextos (como dos pestañas o dispositivos) con la misma cookie de sesión.
    private async Task<(IBrowserContext A, IBrowserContext B)> NewSharedSessionAsync()
    {
        var a = await _fx.NewAuthenticatedContextAsync();
        var b = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl });
        await b.AddCookiesAsync((await a.CookiesAsync()).Select(c => new Cookie
        {
            Name = c.Name,
            Value = c.Value,
            Domain = c.Domain,
            Path = c.Path,
            HttpOnly = c.HttpOnly,
            Secure = c.Secure,
            SameSite = c.SameSite,
        }));
        return (a, b);
    }

    // Con el botón de la cabecera (el formulario lleva el token antiforgery).
    private static async Task LogOutAsync(IBrowserContext context)
    {
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoInteractiveAsync("/");
        await page.GetByTestId("logout-button").ClickAsync();
        await Assertions.Expect(page).ToHaveURLAsync(new System.Text.RegularExpressions.Regex("/login"));
    }
}
