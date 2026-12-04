using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U1: Jobs, Sources y Destinations pintan las fechas en la zona del navegador (Tokio), como el
// Panel, y el CSV de Jobs lleva esa zona.
[Collection("blazor-ui")]
public sealed class BrowserTimeJobsUiTests
{
    private const string BrowserZone = "Asia/Tokyo";
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en");

    private readonly BlazorAppFixture _fx;

    public BrowserTimeJobsUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Jobs_started_uses_the_browser_zone_and_export_carries_it()
    {
        var page = await OpenInTokyoAsync("/jobs");
        var job = await GetJsonAsync<Job>(page, $"/api/jobs/{BlazorAppFixture.OkJobId}");

        var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { Has = page.GetByTestId($"job-id-{BlazorAppFixture.OkJobId}") });
        await Assertions.Expect(row).ToContainTextAsync(InTokyo(job.StartedAt), new() { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId("jobs-export")).ToHaveAttributeAsync("href", new Regex("[?&]tz=Asia%2FTokyo(&|$)"), new() { Timeout = 15000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    [Theory]
    [InlineData("/sources", "conn-src-ui", "UI Source")]
    [InlineData("/destinations", "conn-dst-ui", "UI Dest")]
    public async Task Connections_created_uses_the_browser_zone(string route, string id, string name)
    {
        var page = await OpenInTokyoAsync(route);
        var connection = await GetJsonAsync<Connection>(page, $"/api/connections/{id}");

        var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { HasText = name });
        await Assertions.Expect(row.First).ToContainTextAsync(InTokyo(connection.CreatedAt), new() { Timeout = 15000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    private static string InTokyo(DateTimeOffset at) =>
        TimeZoneInfo.ConvertTime(at, TimeZoneInfo.FindSystemTimeZoneById(BrowserZone)).ToString("g", Culture);

    private async Task<IPage> OpenInTokyoAsync(string route)
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl, TimezoneId = BrowserZone });
        var login = await context.APIRequest.PostAsync("/auth/login", new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(new { key = BlazorAppFixture.UiKey }),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(login.Ok, $"Login failed: HTTP {login.Status}");
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture=en&redirectUri={Uri.EscapeDataString(route)}");
        await page.GotoInteractiveAsync(route);
        return page;
    }

    private static async Task<T> GetJsonAsync<T>(IPage page, string url)
    {
        var response = await page.Context.APIRequest.GetAsync(url);
        Assert.True(response.Ok, $"{url}: HTTP {response.Status}");
        return JsonSerializer.Deserialize<T>(await response.TextAsync(), JsonDefaults.Options)!;
    }
}
