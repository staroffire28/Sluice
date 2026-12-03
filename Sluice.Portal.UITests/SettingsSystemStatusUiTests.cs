using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// F7: Ajustes muestra, junto al dead-man, el último sondeo del scheduler y el espacio libre del volumen
// de DATA_DIR. Con el disco real de la máquina y el scheduler real del portal de pruebas: no se exige
// un estado concreto (puede que aún no haya sondeado), solo que la sección esté y diga ambas cosas.
[Collection("blazor-ui")]
public sealed class SettingsSystemStatusUiTests
{
    private readonly BlazorAppFixture _fx;

    public SettingsSystemStatusUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Settings_shows_last_scheduler_poll_and_free_disk_space()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync("/culture/set?culture=es&redirectUri=%2Fsettings");
        await page.GotoInteractiveAsync("/settings");

        var section = page.GetByTestId("settings-system-status");
        await Assertions.Expect(section).ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });
        await Assertions.Expect(section.GetByTestId("settings-scheduler-last-poll"))
            .ToContainTextAsync(new System.Text.RegularExpressions.Regex("sondeo"));
        await Assertions.Expect(section.GetByTestId("settings-disk-space"))
            .ToContainTextAsync(new System.Text.RegularExpressions.Regex(@"GB de .*GB \(.*%\)"));
        await page.AssertNoBlazorErrorsAsync();
    }
}
