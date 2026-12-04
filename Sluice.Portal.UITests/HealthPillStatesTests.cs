using System.Diagnostics;
using System.Text.Json;
using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// U6: los tres estados de la pastilla de salud se leen (texto a 4,5:1 sobre su fondo), se
// distinguen de la cabecera de marca y entre sí, en claro y en oscuro. "Sin conexión" era un gris
// neutro casi igual que "En línea", y "Degradado" una pastilla del mismo azul que la cabecera.
[Collection("health-pill-states")]
public sealed class HealthPillStatesTests
{
    // Color del texto, contraste del texto con el primer fondo opaco (la pastilla o, si es
    // transparente, la cabecera) y contraste del fondo de la pastilla con la cabecera.
    private const string MeasureJs = """
        el => {
            const parse = c => { const m = c.match(/[\d.]+/g).map(Number); return { r: m[0], g: m[1], b: m[2], a: m.length > 3 ? m[3] : 1 }; };
            const lum = ({ r, g, b }) => {
                const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); };
                return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b);
            };
            const ratio = (x, y) => { const [hi, lo] = [lum(x), lum(y)].sort((a, b) => b - a); return (hi + 0.05) / (lo + 0.05); };
            const opaqueFrom = start => {
                for (let node = start; node; node = node.parentElement) {
                    const c = parse(getComputedStyle(node).backgroundColor);
                    if (c.a > 0) return c;
                }
                return { r: 255, g: 255, b: 255, a: 1 };
            };
            const fg = parse(getComputedStyle(el).color);
            const pill = parse(getComputedStyle(el).backgroundColor);
            const header = opaqueFrom(el.parentElement);
            return { r: fg.r, g: fg.g, b: fg.b, text: ratio(fg, opaqueFrom(el)), pillVsHeader: pill.a > 0 ? ratio(pill, header) : 1 };
        }
        """;

    private readonly HealthPillFixture _fx;

    public HealthPillStatesTests(HealthPillFixture fx) => _fx = fx;

    private sealed record PillLook(double R, double G, double B, double Text, double PillVsHeader);

    [Fact]
    public async Task Health_pill_states_are_legible_and_tell_apart()
    {
        var schemes = new[] { ColorScheme.Light, ColorScheme.Dark };
        var degraded = new Dictionary<ColorScheme, PillLook>();
        foreach (var scheme in schemes)
        {
            degraded[scheme] = await MeasureAsync(_fx.ReachableUrl, scheme, "Degradado");
        }

        // Con DATA_DIR/logs escribible la misma instancia vuelve a "En línea".
        _fx.RepairDataDir();
        foreach (var scheme in schemes)
        {
            var online = await MeasureAsync(_fx.ReachableUrl, scheme, "En línea");
            var offline = await MeasureAsync(_fx.OfflineUrl, scheme, "Sin conexión");
            var states = new[] { ("En línea", online), ("Degradado", degraded[scheme]), ("Sin conexión", offline) };

            foreach (var (name, look) in states)
            {
                Assert.True(look.Text >= 4.5, $"{name} ({scheme}): texto {look.Text:0.00}:1.");
                // Medido tras el arreglo: 2,44:1 (Sin conexión en oscuro) es el más bajo.
                Assert.True(look.PillVsHeader >= 2, $"{name} ({scheme}): pastilla contra cabecera {look.PillVsHeader:0.00}:1.");
            }

            // "Sin conexión" se ve como error: texto de dominante roja (antes, gris neutro).
            Assert.True(offline.R - Math.Max(offline.G, offline.B) >= 60, $"Sin conexión ({scheme}): texto no rojo ({offline.R},{offline.G},{offline.B}).");

            for (var i = 0; i < states.Length; i++)
            {
                for (var j = i + 1; j < states.Length; j++)
                {
                    var (a, x) = states[i];
                    var (b, y) = states[j];
                    var distance = Math.Sqrt(Math.Pow(x.R - y.R, 2) + Math.Pow(x.G - y.G, 2) + Math.Pow(x.B - y.B, 2));
                    Assert.True(distance >= 60, $"{a} y {b} ({scheme}): mismo color de texto ({x.R},{x.G},{x.B}).");
                }
            }
        }
    }

    private async Task<PillLook> MeasureAsync(string baseUrl, ColorScheme scheme, string label)
    {
        var context = await _fx.NewAuthenticatedContextAsync(baseUrl);
        try
        {
            var page = await context.NewPageAsync();
            await page.EmulateMediaAsync(new() { ColorScheme = scheme });
            await page.GotoAsync("/culture/set?culture=es&redirectUri=%2F");
            await page.GotoInteractiveAsync("/");
            var pill = page.Locator("#health-pill");
            await Assertions.Expect(pill).ToHaveTextAsync(label, new() { Timeout = 15000 });
            var json = await pill.EvaluateAsync<JsonElement>(MeasureJs);            return new PillLook(
                json.GetProperty("r").GetDouble(),
                json.GetProperty("g").GetDouble(),
                json.GetProperty("b").GetDouble(),
                json.GetProperty("text").GetDouble(),
                json.GetProperty("pillVsHeader").GetDouble());
        }
        finally
        {
            await context.CloseAsync();
        }
    }
}

// Dos instancias desechables del portal para los estados que la de BlazorAppFixture no puede
// mostrar sin estropear a los demás tests:
// - "Sin conexión": escucha solo en 127.0.0.2. La pastilla consulta /health desde el servidor en
//   localhost:<puerto>, que nadie atiende, así que la consulta falla.
// - "Degradado": DATA_DIR/logs es un fichero, no una carpeta, y /health responde 503. Al borrarlo
//   (RepairDataDir) la misma instancia vuelve a "En línea".
public sealed class HealthPillFixture : IAsyncLifetime
{
    private readonly List<Process> _apps = [];
    private readonly List<string> _dataDirs = [];
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private string _reachableDataDir = "";

    public string OfflineUrl { get; private set; } = "";
    public string ReachableUrl { get; private set; } = "";

    public async Task InitializeAsync()
    {
        OfflineUrl = $"http://127.0.0.2:{BlazorAppFixture.GetFreePort()}";
        ReachableUrl = $"http://127.0.0.1:{BlazorAppFixture.GetFreePort()}";
        StartApp(OfflineUrl, logsAsFile: false);
        _reachableDataDir = StartApp(ReachableUrl, logsAsFile: true);
        await Task.WhenAll(WaitForHttpAsync(OfflineUrl), WaitForHttpAsync(ReachableUrl));

        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
    }

    public void RepairDataDir() => File.Delete(Path.Combine(_reachableDataDir, "logs"));

    public async Task<IBrowserContext> NewAuthenticatedContextAsync(string baseUrl)
    {
        var context = await _browser!.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = baseUrl,
            ExtraHTTPHeaders = new Dictionary<string, string> { ["X-Sluice-Client"] = "ui-tests" },
        });
        var response = await context.APIRequest.PostAsync("/auth/login", new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(new { key = BlazorAppFixture.UiKey }),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        if (!response.Ok)
        {
            throw new InvalidOperationException($"Login failed: HTTP {response.Status} {await response.TextAsync()}");
        }

        return context;
    }

    // Lo mínimo de BlazorAppFixture.StartApp, sin datos sembrados.
    private string StartApp(string url, bool logsAsFile)
    {
        var (dll, workdir) = BlazorAppFixture.LocateApp();
        var dataDir = Path.Combine(Path.GetTempPath(), "sluice-uitest-pill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        if (logsAsFile)
        {
            File.WriteAllText(Path.Combine(dataDir, "logs"), "");
        }

        _dataDirs.Add(dataDir);

        var psi = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            WorkingDirectory = workdir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["ASPNETCORE_URLS"] = url;
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
        psi.Environment["DATA_DIR"] = dataDir;
        psi.Environment["EXECUTION_MODE"] = "local";
        psi.Environment["UI_API_KEY"] = BlazorAppFixture.UiKey;

        var app = new Process { StartInfo = psi };
        // Se drenan stdout/stderr para que el proceso no se bloquee al escribir logs.
        app.OutputDataReceived += (_, _) => { };
        app.ErrorDataReceived += (_, _) => { };
        app.Start();
        app.BeginOutputReadLine();
        app.BeginErrorReadLine();
        _apps.Add(app);
        return dataDir;
    }

    // Cualquier respuesta vale: la instancia "Degradado" contesta 503 a propósito.
    private static async Task WaitForHttpAsync(string url)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        for (var i = 0; i < 60; i++)
        {
            try
            {
                await http.GetAsync($"{url}/health");
                return;
            }
            catch { /* aún arrancando */ }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"{url} no respondió /health en 60s.");
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }

        _playwright?.Dispose();
        foreach (var app in _apps)
        {
            try
            {
                app.Kill(entireProcessTree: true);
                app.WaitForExit(5000);
            }
            catch { /* best effort */ }
        }

        foreach (var dir in _dataDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* el temp es efímero */ }
        }
    }
}

[CollectionDefinition("health-pill-states")]
public sealed class HealthPillStatesCollection : ICollectionFixture<HealthPillFixture> { }
