using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// La marca de Tablas para una tabla SQL que no cuadra con el origen (la pone la etapa SQL en el
// TableState): un botón en la celda Estado que abre un diálogo con las columnas de tipo distinto y las
// que el origen no envía. Una tabla sin marca no tiene botón. Estado sembrado por el test y deshecho
// al terminar.
[Collection("blazor-ui")]
public sealed class TablesColumnDriftUiTests
{
    private const string Entity = "uidrifttable";

    private readonly BlazorAppFixture _fx;

    public TablesColumnDriftUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task A_marked_table_opens_a_dialog_with_the_type_mismatches_and_the_columns_the_source_does_not_send()
    {
        var statePath = Path.Combine(_fx.DataDir, BlazorAppFixture.PipelineId, "state", "pipeline_state.json");
        var original = await File.ReadAllTextAsync(statePath);
        var state = JsonSerializer.Deserialize<PipelineState>(original, JsonDefaults.Options)!;
        var tables = new Dictionary<string, TableState>(state.Tables)
        {
            [Entity] = new TableState
            {
                RowCount = 3,
                LastLoad = DateTimeOffset.UtcNow,
                TypeMismatches = [new ColumnTypeMismatch("Qty", "INT", "DECIMAL(38,6)"), new ColumnTypeMismatch("Code", "BIGINT", "NVARCHAR(MAX)")],
                ColumnsNotInSource = ["Vanished", "Manual"],
            },
        };
        await File.WriteAllTextAsync(statePath, JsonSerializer.Serialize(state with { Tables = tables }, JsonDefaults.Options));

        var context = await _fx.NewAuthenticatedContextAsync();
        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/tables");
            await page.SelectTablesPipelineAsync();

            var open = page.GetByTestId($"column-drift-{Entity}");
            await Assertions.Expect(open).ToBeVisibleAsync(new() { Timeout = 30000 });
            await Assertions.Expect(open).ToHaveAttributeAsync("aria-label", new System.Text.RegularExpressions.Regex(Entity));
            // Sin marca, sin botón.
            await Assertions.Expect(page.GetByTestId($"column-drift-{BlazorAppFixture.TableNames[0]}")).ToHaveCountAsync(0);

            var close = page.GetByTestId("column-drift-close");
            await open.ClickAsync();
            await Assertions.Expect(close).ToBeVisibleAsync(new() { Timeout = 10000 });
            await Assertions.Expect(page.GetByTestId("column-drift-types").Locator("dt")).ToHaveTextAsync(["Qty", "Code"]);
            await Assertions.Expect(page.GetByTestId("column-drift-types").Locator("dd").First).ToContainTextAsync("INT");
            await Assertions.Expect(page.GetByTestId("column-drift-types").Locator("dd").First).ToContainTextAsync("DECIMAL(38,6)");
            await Assertions.Expect(page.GetByTestId("column-drift-not-in-source").Locator("li")).ToHaveTextAsync(["Vanished", "Manual"]);

            await close.ClickAsync();
            await Assertions.Expect(close).ToBeHiddenAsync(new() { Timeout = 10000 });

            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await context.CloseAsync();
            await File.WriteAllTextAsync(statePath, original);
        }
    }
}
