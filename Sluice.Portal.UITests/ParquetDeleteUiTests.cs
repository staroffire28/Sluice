using Microsoft.Playwright;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U2: Parquet solo ofrece Eliminar donde el servicio deja borrar. El consolidado de una tabla que
// sigue en el estado no lo ofrece; un fichero suelto sí. Lo que depende del momento (pipeline
// ocupado) se avisa en el idioma de la interfaz, y si al final no se borró nada (el fichero ya no
// estaba) la página lo dice y actualiza la lista.
[Collection("blazor-ui")]
public sealed class ParquetDeleteUiTests
{
    private const string Pipeline = BlazorAppFixture.ParquetDeletePipelineId;
    private readonly BlazorAppFixture _fx;

    public ParquetDeleteUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task The_consolidated_of_a_live_table_offers_no_delete_and_a_loose_file_does()
    {
        var page = await OpenAsync();
        var live = $"{Pipeline}/{BlazorAppFixture.ParquetDeleteLiveEntity}.parquet";

        // La fila sigue (y se puede descargar), pero sin Eliminar.
        await Assertions.Expect(page.GetByTestId($"parquet-download-{live}")).ToBeVisibleAsync();
        await Assertions.Expect(DeleteButton(page, live)).ToHaveCountAsync(0);
        await Assertions.Expect(DeleteButton(page, $"{Pipeline}/orphan.parquet")).ToBeVisibleAsync();
        await page.AssertNoBlazorErrorsAsync();
    }

    // El lock de ejecución lo tiene otro (un arranque o un reset): el servicio espera su margen y
    // rechaza el borrado; el aviso sale en inglés, el idioma de la interfaz, y el fichero sigue.
    [Fact]
    public async Task A_busy_pipeline_rejection_is_shown_in_the_interface_language()
    {
        var path = $"{Pipeline}/locked.parquet";
        var page = await OpenAsync();
        using (await PipelineRunLock.AcquireAsync(_fx.DataDir, Pipeline, TimeSpan.FromSeconds(10)))
        {
            await DeleteButton(page, path).ClickAsync();
            await page.DialogButton("Delete").ClickAsync(new LocatorClickOptions { Timeout = 15000 });

            await Assertions.Expect(page.GetByText("The pipeline is busy (a start or reset is in progress)."))
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        }

        Assert.True(File.Exists(Path.Combine(_fx.DataDir, "parquet", Pipeline, "locked.parquet")));
        await page.AssertNoBlazorErrorsAsync();
    }

    // El fichero desaparece entre el listado y el borrado: el servicio no borra nada, y la página lo
    // avisa y deja de listarlo.
    [Fact]
    public async Task Deleting_a_file_that_is_already_gone_warns_and_refreshes_the_list()
    {
        var path = $"{Pipeline}/vanish.parquet";
        var page = await OpenAsync();
        await Assertions.Expect(DeleteButton(page, path)).ToBeVisibleAsync();
        File.Delete(Path.Combine(_fx.DataDir, "parquet", Pipeline, "vanish.parquet"));

        await DeleteButton(page, path).ClickAsync();
        await page.DialogButton("Delete").ClickAsync(new LocatorClickOptions { Timeout = 15000 });

        await Assertions.Expect(page.GetByText($"'{path}' was not deleted: it is no longer listed for this pipeline."))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
        await Assertions.Expect(page.GetByTestId($"parquet-download-{path}")).ToHaveCountAsync(0);
        await page.AssertNoBlazorErrorsAsync();
    }

    private async Task<IPage> OpenAsync()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoInteractiveAsync($"/parquet?pipeline={Pipeline}");
        await Assertions.Expect(page.GetByTestId($"parquet-download-{Pipeline}/orphan.parquet"))
            .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        return page;
    }

    // Por su nombre accesible ("Delete {ruta}"), el mismo que leen los lectores de pantalla.
    private static ILocator DeleteButton(IPage page, string path) =>
        page.Locator($"fluent-button[aria-label='Delete {path}']");
}
