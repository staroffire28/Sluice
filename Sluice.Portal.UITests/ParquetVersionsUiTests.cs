using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Parquet → Puntos de restauración: los consolidados de pipe-portal (disco del portal) tienen una
// versión anterior sembrada por el fixture, todas del mismo snapshot. Un solo recorrido: restaurar
// el punto cambia todas las tablas del pipeline, y otra prueba que lo viera después dependería del orden.
[Collection("blazor-ui")]
public sealed class ParquetVersionsUiTests
{
    private readonly BlazorAppFixture _fx;

    public ParquetVersionsUiTests(BlazorAppFixture fx) => _fx = fx;

    // La tabla sin consolidado sigue listada (sin descargar ni borrar) y ya no hay versiones por
    // tabla: el punto del snapshot devuelve las tres, enlaza al job que lo dejó atrás y restaurarlo
    // pide confirmación y lleva al job que recarga SQL.
    [Fact]
    public async Task A_restore_point_takes_every_table_back_and_opens_the_reload_job()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoInteractiveAsync($"/parquet?pipeline={BlazorAppFixture.PortalPipelineId}");
        var missingPath = $"{BlazorAppFixture.PortalPipelineId}/{BlazorAppFixture.PortalMissingEntity}.parquet";
        await Assertions.Expect(page.GetByText("Consolidated missing: restore a point")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await Assertions.Expect(page.GetByTestId($"parquet-download-{missingPath}")).ToHaveCountAsync(0);
        await Assertions.Expect(page.Locator("[data-testid^='parquet-versions-']")).ToHaveCountAsync(0);

        await page.GetByTestId("parquet-restore-points").ClickAsync();
        var snapshot = BlazorAppFixture.PortalPointSnapshot;
        await Assertions.Expect(page.GetByTestId($"parquet-point-{snapshot}")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await Assertions.Expect(page.GetByTestId($"parquet-point-tables-{snapshot}")).ToHaveTextAsync("3");
        await Assertions.Expect(page.GetByTestId($"parquet-point-job-{snapshot}")).ToHaveAttributeAsync("href", $"/jobs/{BlazorAppFixture.PortalJobId}");
        // Snapshot, fecha e id del job se leen enteros: ninguna celda se recorta, ni a lo ancho con
        // "…" ni a lo alto (el id largo se parte en dos líneas y la fila tiene que crecer).
        var clipped = await page.GetByTestId("parquet-points-table").EvaluateAsync<string[]>(
            "t => [...t.querySelectorAll('td')].filter(c => c.scrollWidth > c.clientWidth + 1 || c.scrollHeight > c.clientHeight + 1).map(c => c.innerText)");
        Assert.Empty(clipped);

        await page.GetByTestId($"parquet-restore-{snapshot}").ClickAsync();
        await Assertions.Expect(page.GetByTestId("parquet-restore-confirmation")).ToContainTextAsync("3 table(s)");
        // La tabla pendiente de un restore anterior que no terminó también se recarga.
        await Assertions.Expect(page.GetByTestId("parquet-restore-confirmation")).ToContainTextAsync("1 table(s) from an earlier restore");
        await page.GetByTestId("parquet-restore-confirm").ClickAsync();

        await page.WaitForURLAsync("**/jobs/job-pipe-portal-resync-*", new PageWaitForURLOptions { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId("job-flow")).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await page.AssertNoBlazorErrorsAsync();
    }
}
