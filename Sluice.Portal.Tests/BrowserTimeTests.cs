using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

public class BrowserTimeTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 10, 22, 0, 0, 0, TimeSpan.Zero);

    private sealed class FakeJs(Func<string?> timeZone) : IJSRuntime
    {
        public int Calls { get; private set; }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Assert.Equal("sluiceUi.timeZone", identifier);
            Calls++;
            return ValueTask.FromResult((TValue)(object?)timeZone()!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private static BrowserTime Create(FakeJs js) => new(js, NullLogger<BrowserTime>.Instance);

    [Fact]
    public void Uses_the_server_zone_until_the_browser_zone_is_known()
    {
        var time = Create(new FakeJs(() => "Asia/Tokyo"));

        Assert.Equal(TimeZoneInfo.Local, time.Zone);
        Assert.Equal(TimeZoneInfo.ConvertTime(Midnight, TimeZoneInfo.Local), time.ToLocal(Midnight));
    }

    [Fact]
    public async Task Converts_to_the_browser_zone_and_asks_only_once()
    {
        var js = new FakeJs(() => "Asia/Tokyo");
        var time = Create(js);

        Assert.True(await time.InitAsync());
        Assert.False(await time.InitAsync());

        Assert.Equal(1, js.Calls);
        Assert.Equal("09:00", time.Format(Midnight, "HH:mm"));
        Assert.Equal(TimeSpan.FromHours(9), time.ToLocal(Midnight).Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Not/AZone")]
    public async Task Keeps_the_server_zone_when_the_browser_zone_is_unknown(string? id)
    {
        var time = Create(new FakeJs(() => id));

        Assert.False(await time.InitAsync());
        Assert.Equal(TimeZoneInfo.Local, time.Zone);
    }

    [Fact]
    public async Task Keeps_the_server_zone_when_the_js_call_fails()
    {
        var time = Create(new FakeJs(() => throw new JSException("no circuit")));

        Assert.False(await time.InitAsync());
        Assert.Equal(TimeZoneInfo.Local, time.Zone);
    }

    // Lo esperado se arma con la misma cultura: los patrones de "g" cambian con la versión de ICU.
    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public async Task Formats_with_the_current_culture(string culture)
    {
        var time = Create(new FakeJs(() => "Asia/Tokyo"));
        await time.InitAsync();
        var expected = new DateTimeOffset(2026, 10, 22, 9, 0, 0, TimeSpan.FromHours(9)).ToString("g", CultureInfo.GetCultureInfo(culture));

        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.Equal(expected, time.Format(Midnight));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
