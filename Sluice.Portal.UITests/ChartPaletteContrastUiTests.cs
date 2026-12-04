using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U5: cada serie de las gráficas se ve sobre su fondo (3:1, WCAG 1.4.11) en claro y en oscuro, ya
// con la opacidad con que Apex la pinta, y el donut de estados da a cada estado su color, sin
// repetir. Antes, la misma paleta fija en los dos temas: en oscuro el azul de marca quedaba a
// 1,16:1, y el donut repetía colores a partir del quinto estado.
[Collection("blazor-ui")]
public sealed class ChartPaletteContrastUiTests
{
    // Color pintado de cada barra, línea o porción (mezclado con el fondo según su opacidad) y su
    // contraste con el primer fondo opaco de la gráfica. Las barras a 0 no se pintan (fill none).
    private const string MeasureJs = """
        () => {
            const parse = c => { const m = c.match(/[\d.]+/g).map(Number); return { r: m[0], g: m[1], b: m[2], a: m.length > 3 ? m[3] : 1 }; };
            const lum = ({ r, g, b }) => { const f = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); }; return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b); };
            const ratio = (x, y) => { const [hi, lo] = [lum(x), lum(y)].sort((a, b) => b - a); return (hi + 0.05) / (lo + 0.05); };
            const opaqueFrom = start => { for (let n = start; n; n = n.parentElement) { const c = parse(getComputedStyle(n).backgroundColor); if (c.a > 0) return c; } return { r: 255, g: 255, b: 255, a: 1 }; };
            const hex = c => '#' + [c.r, c.g, c.b].map(v => Math.round(v).toString(16).padStart(2, '0')).join('');
            const out = [];
            for (const canvas of document.querySelectorAll('.apexcharts-canvas')) {
                const chart = canvas.querySelector('.apexcharts-title-text')?.textContent ?? '';
                const bg = opaqueFrom(canvas);
                for (const el of canvas.querySelectorAll('.apexcharts-bar-area, .apexcharts-line, .apexcharts-pie-area')) {
                    const cs = getComputedStyle(el);
                    const line = el.classList.contains('apexcharts-line');
                    const raw = line ? cs.stroke : cs.fill;
                    if (!raw.startsWith('rgb')) continue;
                    const c = parse(raw);
                    const a = parseFloat(line ? cs.strokeOpacity : cs.fillOpacity) * parseFloat(cs.opacity) * c.a;
                    const painted = { r: c.r * a + bg.r * (1 - a), g: c.g * a + bg.g * (1 - a), b: c.b * a + bg.b * (1 - a) };
                    out.push({ chart, series: el.closest('.apexcharts-series')?.getAttribute('seriesName') ?? '', color: hex(c), painted: hex(painted), background: hex(bg), ratio: ratio(painted, bg) });
                }
            }
            return JSON.stringify(out);
        }
        """;

    // Con la cultura en inglés, el nombre de serie de cada porción del donut (Apex quita los espacios).
    private static readonly Dictionary<ColorScheme, Dictionary<string, string>> StatusColors = new()
    {
        [ColorScheme.Light] = new() { ["Running"] = "#0f6cbd", ["OK"] = "#107c10", ["Error"] = "#d13438", ["Partial"] = "#8a6200", ["Stalled"] = "#bc4b09", ["Cancelled"] = "#616161" },
        [ColorScheme.Dark] = new() { ["Running"] = "#479ef5", ["OK"] = "#54b054", ["Error"] = "#dc626d", ["Partial"] = "#fde300", ["Stalled"] = "#faa06b", ["Cancelled"] = "#adadad" },
    };

    private const string DonutTitle = "Status distribution";

    private readonly BlazorAppFixture _fx;

    public ChartPaletteContrastUiTests(BlazorAppFixture fx) => _fx = fx;

    private sealed record Mark(string Chart, string Series, string Color, string Painted, string Background, double Ratio);

    [Fact]
    public async Task Chart_series_reach_3_to_1_in_both_themes_and_each_status_keeps_its_color()
    {
        // El fixture tiene Running, Ok, Partial y Error: faltan Blocked y Cancelled (en un pipeline
        // que no existe, para no tocar los de otros tests). Una tarea en error pinta la tercera serie
        // de la cola, y un job con filas de "account" las gráficas de crecimiento de esa tabla.
        var now = DateTimeOffset.UtcNow;
        var blocked = JobPath("job-ui-palette-blocked");
        var files = new List<string> { blocked, JobPath("job-ui-palette-cancelled"), JobPath("job-ui-palette-growth") };
        var task = Path.Combine(_fx.DataDir, "tasks", "sql", "error", "task-ui-palette.json");
        files.Add(task);
        WriteJson(blocked, FinishedJob("job-ui-palette-blocked", "pipe-ui-palette", JobStatus.Blocked, now));
        WriteJson(files[1], FinishedJob("job-ui-palette-cancelled", "pipe-ui-palette", JobStatus.Cancelled, now));
        WriteJson(files[2], FinishedJob("job-ui-palette-growth", BlazorAppFixture.PipelineId, JobStatus.Ok, now.AddDays(-1)) with
        {
            Entities = [new JobEntityResult { Entity = BlazorAppFixture.TableNames[0], Status = "ok", CsvRows = 40, SqlRows = 140 }],
        });
        WriteJson(task, new PipelineTask { Id = "task-ui-palette", Stage = PipelineStage.Sql, PipelineId = "pipe-ui-palette", JobId = "job-ui-palette-blocked", Status = PipelineTaskStatus.Error });
        try
        {
            foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
            {
                var page = await OpenAsync(scheme);
                var analytics = await MeasureAsync(page, "/analytics", scheme);
                var growth = await MeasureAsync(page, $"/tables/{BlazorAppFixture.PipelineId}/{BlazorAppFixture.TableNames[0]}/analytics", scheme);

                foreach (var m in analytics.Concat(growth))
                {
                    Assert.True(m.Ratio >= 3, $"{scheme}, {m.Chart} / {m.Series}: {m.Color} pintado {m.Painted} sobre {m.Background} a {m.Ratio:0.00}:1.");
                }

                // Las tres series de la paleta salen (Success y Error de jobs por día, y los errores
                // de la cola) y se distinguen entre sí; y las dos gráficas de la tabla se pintan.
                Assert.Equal(3, analytics.Where(m => m.Chart != DonutTitle).Select(m => m.Color).Distinct().Count());
                Assert.Equal(2, growth.Select(m => m.Chart).Distinct().Count());

                var donut = analytics.Where(m => m.Chart == DonutTitle).ToDictionary(m => m.Series, m => m.Painted);
                Assert.Equal(StatusColors[scheme], donut);
                await page.Context.CloseAsync();
            }

            // El color va con el estado, no con la posición: sin Blocked, los demás no cambian.
            File.Delete(blocked);
            var light = await OpenAsync(ColorScheme.Light);
            var withoutBlocked = (await MeasureAsync(light, "/analytics", ColorScheme.Light))
                .Where(m => m.Chart == DonutTitle).ToDictionary(m => m.Series, m => m.Painted);
            Assert.Equal(StatusColors[ColorScheme.Light].Where(kv => kv.Key != "Stalled").ToDictionary(), withoutBlocked);
            await light.AssertNoBlazorErrorsAsync();
            await light.Context.CloseAsync();
        }
        finally
        {
            foreach (var file in files)
            {
                File.Delete(file);
            }
        }
    }

    private async Task<IPage> OpenAsync(ColorScheme scheme)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.SetViewportSizeAsync(1366, 1800);
        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = scheme });
        await page.GotoAsync("/culture/set?culture=en&redirectUri=%2F");
        return page;
    }

    private static async Task<List<Mark>> MeasureAsync(IPage page, string url, ColorScheme scheme)
    {
        await page.GotoInteractiveAsync(url);
        // El tema oscuro llega tras el primer render (las gráficas se montan de nuevo en oscuro).
        var selector = scheme == ColorScheme.Dark ? ".apexcharts-canvas.apexcharts-theme-dark" : ".apexcharts-canvas.apexcharts-theme-light";
        await Assertions.Expect(page.Locator(selector).First).ToBeVisibleAsync(new() { Timeout = 15000 });
        // Apex anima la entrada de barras y porciones: se mide con la gráfica ya quieta.
        await page.WaitForTimeoutAsync(2000);
        var marks = JsonSerializer.Deserialize<List<Mark>>(await page.EvaluateAsync<string>(MeasureJs), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.NotEmpty(marks);        return marks;
    }

    private string JobPath(string id) => Path.Combine(_fx.DataDir, "jobs", id + ".json");

    private static Job FinishedJob(string id, string pipelineId, JobStatus status, DateTimeOffset at) => new()
    {
        Id = id,
        PipelineId = pipelineId,
        Type = JobType.Incremental,
        Status = status,
        StartedAt = at.AddMinutes(-10),
        FinishedAt = at.AddMinutes(-9),
    };

    private static void WriteJson<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(value, JsonDefaults.Options));
    }
}
