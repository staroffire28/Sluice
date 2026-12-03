using System.Text.Json;
using Microsoft.Playwright;

namespace Sluice.Portal.UITests;

// A1 (3b): la retención del registro de actividad se ajusta en Ajustes junto a la de jobs; se guarda
// en settings.json y un valor por debajo del mínimo (90) se rechaza sin guardar.
[Collection("blazor-ui")]
public sealed class SettingsAuditRetentionUiTests
{
    private readonly BlazorAppFixture _fx;

    public SettingsAuditRetentionUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Audit_retention_appears_saves_and_rejects_less_than_90_days()
    {
        var path = Path.Combine(_fx.DataDir, "settings.json");
        var original = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        try
        {
            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/settings");

            var field = page.GetByTestId("settings-audit-retention-days");
            await field.WaitForAsync(new LocatorWaitForOptions { Timeout = 30000 });
            await Assertions.Expect(page.GetByText("Activity log retention (days)").First).ToBeVisibleAsync();
            var input = field.Locator("input");
            await Assertions.Expect(input).ToHaveValueAsync("90");

            await input.FillAsync("120");
            await input.BlurAsync();
            await page.GetByTestId("settings-save").ClickAsync();
            await Assertions.Expect(page.GetByText("Settings saved").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
            using (var saved = JsonDocument.Parse(await File.ReadAllTextAsync(path)))
            {
                Assert.Equal(120, saved.RootElement.GetProperty("auditRetentionDays").GetInt32());
            }

            await input.FillAsync("30");
            await input.BlurAsync();
            await page.GetByTestId("settings-save").ClickAsync();
            await Assertions.Expect(page.GetByText("The activity log retention must be at least 90 days.").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 10000 });
            using (var kept = JsonDocument.Parse(await File.ReadAllTextAsync(path)))
            {
                Assert.Equal(120, kept.RootElement.GetProperty("auditRetentionDays").GetInt32());
            }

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
