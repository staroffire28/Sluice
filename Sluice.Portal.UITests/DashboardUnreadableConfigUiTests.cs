using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// F4: un pipeline cuyo JSON no se puede leer desaparecía del portal sin aviso. El Panel lo nombra
// (ruta relativa a DATA_DIR) y el aviso se va en cuanto el fichero ya no está.
[Collection("blazor-ui")]
public sealed class DashboardUnreadableConfigUiTests
{
    private readonly BlazorAppFixture _fx;

    public DashboardUnreadableConfigUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Dashboard_names_an_unreadable_pipeline_file_until_it_is_removed()
    {
        var path = Path.Combine(_fx.DataDir, "pipelines", "pipe-ui-corrupt.json");
        try
        {
            // Sin modificar desde hace 5 min: no es una escritura a medias, se confirma al listarlo.
            await File.WriteAllTextAsync(path, "{ no es json");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));

            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(1366, 768);
            await page.GotoInteractiveAsync("/");

            var warning = page.GetByTestId("dashboard-unreadable-config");
            await Assertions.Expect(warning).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
            await Assertions.Expect(warning).ToContainTextAsync("pipelines/pipe-ui-corrupt.json");
            await Assertions.Expect(warning).ToContainTextAsync("scheduler");
            await Assertions.Expect(warning).Not.ToContainTextAsync(_fx.DataDir);

            File.Delete(path);

            // El Panel se refresca solo (cada 15 s sin jobs en curso): el aviso desaparece sin recargar.
            await Assertions.Expect(warning).ToHaveCountAsync(0, new LocatorAssertionsToHaveCountOptions { Timeout = 30000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Sin ficheros ilegibles no se pinta ningún aviso (el alto del Panel no cambia).
    [Fact]
    public async Task Dashboard_shows_no_unreadable_warning_when_every_file_reads()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoInteractiveAsync("/");
        await page.GetByTestId("dashboard-queue").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });

        await Assertions.Expect(page.GetByTestId("dashboard-unreadable-config")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByTestId("dashboard-unreadable-jobs")).ToHaveCountAsync(0);
    }
}
