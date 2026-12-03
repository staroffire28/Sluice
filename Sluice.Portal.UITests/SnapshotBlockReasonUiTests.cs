using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;

namespace Sluice.Portal.UITests;

// U4: con el changelog ausente, Snapshots explica el bloqueo en el idioma elegido, no en inglés.
[Collection("blazor-ui")]
public sealed class SnapshotBlockReasonUiTests
{
    private readonly BlazorAppFixture _fx;

    public SnapshotBlockReasonUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Block_reason_is_shown_in_the_chosen_language()
    {
        const string container = "snapblock";
        const string connectionId = "conn-snap-block";
        const string pipelineId = "pipe-snap-block";
        const string pipelineName = "Snapshot Block";
        var root = Path.Combine(_fx.LocalSourceRoot, container);
        Directory.CreateDirectory(Path.Combine(root, "2026-01-01T00.00.00Z"));

        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync("/culture/set?culture=es&redirectUri=%2F");
        var api = page.Context.APIRequest;
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = "Snapshot Block Local",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = container },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        try
        {
            await page.GotoInteractiveAsync("/snapshots");
            await page.GetByTestId("snapshots-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });

            await Assertions.Expect(page.GetByText("El changelog está vacío o no existe")).ToBeVisibleAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByText("Changelog empty or missing")).ToHaveCountAsync(0);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task PostJsonAsync(IAPIRequestContext api, string url, object body)
    {
        var response = await api.PostAsync(url, new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(body, body.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(response.Ok, $"POST {url}: HTTP {response.Status} {await response.TextAsync()}");
    }
}
