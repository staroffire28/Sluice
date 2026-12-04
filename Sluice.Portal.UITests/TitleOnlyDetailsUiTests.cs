using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// Lo que antes solo estaba en el atributo title (tooltip de ratón) se tiene que poder leer en móvil y
// con teclado: en Logs, el mensaje completo y los ids de una entrada; en Conciliación, las muestras de
// Id de la comparación de valores y el error de una tabla que no se pudo comparar. Cada página abre un
// diálogo de detalle desde un control enfocable (en Logs, la propia celda Mensaje), con el contenido
// como texto.
[Collection("blazor-ui")]
public sealed class TitleOnlyDetailsUiTests
{
    private const string LogToken = "uitestdetailtoken";
    private const string LogJobId = "job-ui-detail-incremental-20261118T101500-7f3a9c2e-5b1d0c44";
    private const string LogHost = "uitest-detail-host-01";

    // Largo, con un tramo sin espacios (una ruta) y un salto de línea: en la rejilla se recorta.
    private static readonly string LogMessage =
        $"{LogToken}: SQL stage failed while merging the staging table into the destination after several retries — " +
        "abfss://container@uitestaccount.dfs.core.windows.net/pipe-ui/consolidated/generaljournalaccountentry/part-00000-7f3a9c2e.snappy.parquet" +
        "\nSecond line: SqlException: Timeout expired. The timeout period elapsed prior to completion of the operation.";

    private const string SamplesEntity = "uivalsamples";
    private const string ErrorEntity = "uivalerror";
    private const string NoSamplesEntity = "uivalnosamples";
    private const string ValuesError = "Falta el parquet o el schema consolidado en ADLS (uitest).";
    private static readonly string[] SampleDifferent = ["5637144576", "5637144577"];
    private static readonly string[] SampleMissing = ["5637144600"];
    private static readonly string[] SampleExtra = ["5637144700", "5637144701", "5637144702"];

    private readonly BlazorAppFixture _fx;

    public TitleOnlyDetailsUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Logs_entry_details_open_by_keyboard_at_mobile_width_with_the_full_message()
    {
        var entry = new ActivityLogEntry
        {
            Timestamp = DateTimeOffset.UtcNow.AddMinutes(-3),
            Source = "system",
            Level = "error",
            Action = "job.sql.failed",
            Message = LogMessage,
            PipelineId = BlazorAppFixture.PipelineId,
            JobId = LogJobId,
            Host = LogHost,
        };
        var file = Path.Combine(_fx.DataDir, "logs", "activity-uitest-detail.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        // Una entrada por línea, como la escribe ActivityLogStore (JsonDefaults indenta).
        var line = JsonSerializer.Serialize(entry, JsonDefaults.Options).Replace("\r", "").Replace("\n", " ");
        await File.WriteAllTextAsync(file, line + Environment.NewLine);

        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.SetViewportSizeAsync(375, 812);
            await page.GotoInteractiveAsync("/logs");

            var search = page.GetByTestId("logs-search").Locator("input");
            await search.FillAsync(LogToken, new LocatorFillOptions { Timeout = 10000 });
            await search.PressAsync("Tab");

            var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = LogToken });
            await Assertions.Expect(row).ToHaveCountAsync(1, new() { Timeout = 15000 });
            // La celda Mensaje es el control: un botón cuyo nombre es el propio texto del mensaje.
            var open = row.GetByRole(AriaRole.Button, new() { Name = LogToken });
            await Assertions.Expect(open).ToHaveAttributeAsync("data-testid", "log-detail");
            await Assertions.Expect(open).ToHaveAttributeAsync("aria-haspopup", "dialog");
            var close = page.GetByTestId("log-detail-close");
            var message = page.GetByTestId("log-detail-message");

            for (var attempt = 0; attempt < 2; attempt++)
            {
                await open.FocusAsync();
                await Assertions.Expect(open).ToBeFocusedAsync();
                await page.Keyboard.PressAsync("Enter");
                await Assertions.Expect(close).ToBeVisibleAsync(new() { Timeout = 10000 });

                // El mensaje entero como texto, partido en varias líneas y sin recortar a 375px.
                await Assertions.Expect(message).ToBeVisibleAsync();
                Assert.Equal(LogMessage, await message.TextContentAsync());
                var overflow = await message.EvaluateAsync<string>(
                    "e => { const r = e.getBoundingClientRect(); return `${e.scrollWidth - e.clientWidth}|${Math.round(r.right)}|${window.innerWidth}`; }");
                var parts = overflow.Split('|').Select(int.Parse).ToArray();
                Assert.True(parts[0] <= 0 && parts[1] <= parts[2], $"El mensaje no cabe en el diálogo: {overflow}");

                await Assertions.Expect(page.GetByTestId("log-detail-job")).ToHaveTextAsync(LogJobId);
                await Assertions.Expect(page.GetByTestId("log-detail-pipeline")).ToContainTextAsync(BlazorAppFixture.PipelineId);
                await Assertions.Expect(page.GetByTestId("log-detail-pipeline")).ToContainTextAsync("UI Pipeline");
                await Assertions.Expect(page.GetByTestId("log-detail-host")).ToHaveTextAsync(LogHost);
                await Assertions.Expect(page.GetByTestId("log-detail-action")).ToHaveTextAsync("job.sql.failed");
                // Fecha con segundos (formato "G"): la rejilla solo enseña horas y minutos.
                await Assertions.Expect(page.GetByTestId("log-detail-date")).ToHaveTextAsync(new System.Text.RegularExpressions.Regex(@"\d{1,2}:\d{2}:\d{2}"));

                await page.Keyboard.PressAsync("Escape");
                await Assertions.Expect(close).ToBeHiddenAsync(new() { Timeout = 10000 });
            }

            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
            // El DataDir es de toda la colección: la entrada sembrada no debe salir en otros tests de Logs.
            File.Delete(file);
        }
    }

    [Fact]
    public async Task Value_comparison_details_show_the_sample_ids_and_the_error_by_keyboard()
    {
        // Reporte de valores de pipe-ui: sin puntero "latest-", el store elige el más reciente.
        var reportDir = Path.Combine(_fx.DataDir, "reports", "values");
        var reportPath = Path.Combine(reportDir, "values-uitest-detail.json");
        var pointerPath = Path.Combine(reportDir, $"latest-{BlazorAppFixture.PipelineId}.json");
        Directory.CreateDirectory(reportDir);
        File.Delete(pointerPath);
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(new ValueCompareReport
        {
            Id = "values-uitest-detail",
            PipelineId = BlazorAppFixture.PipelineId,
            JobId = "uitest-detail",
            Entities =
            [
                new ValueCompareEntityResult
                {
                    Entity = SamplesEntity, SourceRows = 100, DestinationRows = 102, Matching = 94,
                    Different = 2, MissingInDestination = 1, ExtraInDestination = 3,
                    SampleDifferent = [.. SampleDifferent], SampleMissing = [.. SampleMissing], SampleExtra = [.. SampleExtra],
                },
                new ValueCompareEntityResult { Entity = ErrorEntity, Error = ValuesError },
                // Con diferencias pero sin muestras (p. ej. un reporte antiguo): sale en la tabla, sin detalle.
                new ValueCompareEntityResult { Entity = NoSamplesEntity, SourceRows = 10, DestinationRows = 10, Matching = 9, Different = 1 },
            ],
        }, JsonDefaults.Options));

        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/reconcile");
            await page.GetByTestId("recon-pipeline").ClickAsync(new() { Timeout = 30000 });
            await page.FluentOption("UI Pipeline").ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"values-row-{SamplesEntity}")).ToBeVisibleAsync(new() { Timeout = 15000 });

            var close = page.GetByTestId("values-detail-close");

            await OpenDetailByKeyboardAsync(page, SamplesEntity);
            await Assertions.Expect(close).ToBeVisibleAsync(new() { Timeout = 10000 });
            await Assertions.Expect(page.GetByTestId("values-detail-different").Locator("li")).ToHaveTextAsync(SampleDifferent);
            await Assertions.Expect(page.GetByTestId("values-detail-missing").Locator("li")).ToHaveTextAsync(SampleMissing);
            await Assertions.Expect(page.GetByTestId("values-detail-extra").Locator("li")).ToHaveTextAsync(SampleExtra);
            await Assertions.Expect(page.GetByTestId("values-detail-error")).ToHaveCountAsync(0);
            await page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(close).ToBeHiddenAsync(new() { Timeout = 10000 });

            await OpenDetailByKeyboardAsync(page, ErrorEntity);
            await Assertions.Expect(close).ToBeVisibleAsync(new() { Timeout = 10000 });
            await Assertions.Expect(page.GetByTestId("values-detail-error")).ToHaveTextAsync(ValuesError);
            await Assertions.Expect(page.GetByTestId("values-detail-different")).ToHaveCountAsync(0);
            await close.ClickAsync();
            await Assertions.Expect(close).ToBeHiddenAsync(new() { Timeout = 10000 });

            // Sin muestras ni error no hay nada que ver: el menú no ofrece el detalle.
            await page.GetByTestId($"values-actions-{NoSamplesEntity}").ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId($"values-compare-{NoSamplesEntity}")).ToBeVisibleAsync(new() { Timeout = 10000 });
            await Assertions.Expect(page.GetByTestId($"values-detail-{NoSamplesEntity}")).ToHaveCountAsync(0);

            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
            File.Delete(reportPath);
            File.Delete(pointerPath);
        }
    }

    // Solo teclado: foco en el botón del menú de la fila, Enter lo abre y Enter elige el detalle.
    private static async Task OpenDetailByKeyboardAsync(IPage page, string entity)
    {
        var trigger = page.GetByTestId($"values-actions-{entity}");
        await trigger.FocusAsync();
        await Assertions.Expect(trigger).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Enter");
        var item = page.GetByTestId($"values-detail-{entity}");
        await Assertions.Expect(item).ToBeFocusedAsync(new() { Timeout = 10000 });
        await page.Keyboard.PressAsync("Enter");
    }
}
