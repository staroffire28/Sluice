using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// Diagnóstico de errores conocidos en el detalle de job: el aviso muestra la causa concreta (no el
// resumen genérico de la etapa) con qué hacer y el mensaje original; un error desconocido sigue
// mostrando su mensaje tal cual.
[Collection("blazor-ui")]
public sealed class ErrorDiagnosisTests
{
    private readonly BlazorAppFixture _fx;

    public ErrorDiagnosisTests(BlazorAppFixture fx) => _fx = fx;

    private async Task<IPage> OpenJobAsync(string jobId)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoInteractiveAsync($"/jobs/{jobId}");
        await page.GetByTestId("job-alert").WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
        return page;
    }

    [Fact]
    public async Task A_known_error_shows_its_cause_what_to_do_and_the_original_message()
    {
        var page = await OpenJobAsync(BlazorAppFixture.KnownErrorJobId);

        var diagnosis = page.GetByTestId("job-alert").GetByTestId("error-diagnosis");
        await Assertions.Expect(diagnosis).ToHaveAttributeAsync("data-code", "sql.login");
        await Assertions.Expect(diagnosis).ToContainTextAsync("Could not sign in to SQL Server");
        await Assertions.Expect(diagnosis).ToContainTextAsync("What to do");
        await Assertions.Expect(diagnosis).ToContainTextAsync("Login failed for user 'loader'");
        await Assertions.Expect(page.GetByTestId("job-alert")).Not.ToContainTextAsync("completed with entity errors");
        await Assertions.Expect(diagnosis.GetByTestId("error-diagnosis-link")).ToHaveAttributeAsync("href", "destinations");
        await Assertions.Expect(page.GetByTestId("entity-error-account")).ToHaveTextAsync("Could not sign in to SQL Server");
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task An_unknown_error_keeps_its_message()
    {
        var page = await OpenJobAsync(BlazorAppFixture.ErrorJobId);

        await Assertions.Expect(page.GetByTestId("job-alert")).ToContainTextAsync("Fallo simulado (seed UI test).");
        await Assertions.Expect(page.GetByTestId("error-diagnosis")).ToHaveCountAsync(0);
    }
}
