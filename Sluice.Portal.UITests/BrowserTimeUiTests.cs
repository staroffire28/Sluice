using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// Las fechas se pintan en la zona del navegador y en la cultura elegida, no en las del servidor:
// con el navegador en Tokio, el "Último dato" sembrado sale convertido a la hora de Tokio.
[Collection("blazor-ui")]
public sealed class BrowserTimeUiTests
{
    private const string BrowserZone = "Asia/Tokyo";

    private readonly BlazorAppFixture _fx;

    public BrowserTimeUiTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public async Task Tables_last_data_uses_the_browser_zone_and_culture(string culture)
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl, TimezoneId = BrowserZone });
        var login = await context.APIRequest.PostAsync("/auth/login", new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(new { key = BlazorAppFixture.UiKey }),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(login.Ok, $"Login failed: HTTP {login.Status}");
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2Ftables");

        await page.GotoInteractiveAsync("/tables");
        await page.SelectTablesPipelineAsync();

        var entity = BlazorAppFixture.TableNames[0];
        var statePath = Path.Combine(_fx.DataDir, BlazorAppFixture.PipelineId, "state", "pipeline_state.json");
        var state = JsonSerializer.Deserialize<PipelineState>(await File.ReadAllTextAsync(statePath), JsonDefaults.Options)!;
        var lastLoad = state.Tables[entity].LastLoad!.Value;
        var expected = TimeZoneInfo.ConvertTime(lastLoad, TimeZoneInfo.FindSystemTimeZoneById(BrowserZone))
            .ToString("g", CultureInfo.GetCultureInfo(culture));

        await Assertions.Expect(page.GetByTestId($"last-data-{entity}")).ToHaveTextAsync(expected, new() { Timeout = 15000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    // El CSV de Logs filtra los días y escribe las horas en la misma zona que la tabla.
    [Fact]
    public async Task Logs_export_link_carries_the_browser_zone()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl, TimezoneId = BrowserZone });
        var login = await context.APIRequest.PostAsync("/auth/login", new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(new { key = BlazorAppFixture.UiKey }),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(login.Ok, $"Login failed: HTTP {login.Status}");
        var page = await context.NewPageAsync();

        await page.GotoInteractiveAsync("/logs");

        await Assertions.Expect(page.GetByTestId("logs-export")).ToHaveAttributeAsync("href", new Regex("[?&]tz=Asia%2FTokyo(&|$)"), new() { Timeout = 15000 });
        await page.AssertNoBlazorErrorsAsync();
    }
}
