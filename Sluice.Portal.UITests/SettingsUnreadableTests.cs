using System.Text.Json;
using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// F5: con settings.json ilegible, Ajustes avisa de que muestra los valores por defecto y no
// sobrescribe el fichero sin una confirmación explícita.
[Collection("blazor-ui")]
public sealed class SettingsUnreadableTests
{
    private readonly BlazorAppFixture _fx;

    public SettingsUnreadableTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Settings_unreadable_warns_and_saves_only_after_confirming()
    {
        var path = Path.Combine(_fx.DataDir, "settings.json");
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        try
        {
            await File.WriteAllTextAsync(path, "{ no es json");

            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/settings");

            await Assertions.Expect(page.GetByText("settings.json cannot be read").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 30000 });

            await page.GetByTestId("settings-save").ClickAsync();
            var confirm = page.GetByTestId("settings-overwrite-confirm");
            await confirm.WaitForAsync(new LocatorWaitForOptions { Timeout = 10000 });
            Assert.Equal("{ no es json", await File.ReadAllTextAsync(path));
            await Assertions.Expect(page.GetByText("Settings saved")).ToHaveCountAsync(0);

            await confirm.ClickAsync();

            await Assertions.Expect(page.GetByText("Settings saved").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
            using (JsonDocument.Parse(await File.ReadAllTextAsync(path)))
            {
            }

            await Assertions.Expect(page.GetByText("settings.json cannot be read")).ToHaveCountAsync(0);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            if (original is null)
            {
                File.Delete(path);
            }
            else
            {
                await File.WriteAllTextAsync(path, original);
            }
        }
    }
}
