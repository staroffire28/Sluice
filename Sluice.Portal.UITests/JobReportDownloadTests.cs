using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// El PDF del job se descarga desde el detalle con el nombre en el idioma elegido.
[Collection("blazor-ui")]
public sealed class JobReportDownloadTests
{
    private readonly BlazorAppFixture _fx;

    public JobReportDownloadTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es", "reporte")]
    [InlineData("en", "report")]
    public async Task Job_report_downloads_a_pdf_named_in_the_chosen_language(string culture, string prefix)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        await page.GotoInteractiveAsync($"/jobs/{BlazorAppFixture.OkJobId}");

        var download = await page.RunAndWaitForDownloadAsync(
            () => page.GetByTestId("job-report").ClickAsync(),
            new() { Timeout = 30000 });

        Assert.Equal($"{prefix}-{BlazorAppFixture.OkJobId}.pdf", download.SuggestedFilename);
        var path = await download.PathAsync();
        var head = new byte[4];
        await using (var file = File.OpenRead(path))
        {
            await file.ReadExactlyAsync(head);
        }

        Assert.Equal("%PDF"u8.ToArray(), head);
        await page.AssertNoBlazorErrorsAsync();
    }
}
