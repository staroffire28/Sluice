using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;

namespace Sluice.Portal.UITests;

// D2: cambiar el destino de un pipeline con un job en curso se rechaza con un aviso traducido, y el
// pipeline sigue con su destino.
[Collection("blazor-ui")]
public sealed class BusyRetargetUiTests
{
    private const string OtherDestId = "conn-dst-busy-alt";
    private const string OtherDestName = "Busy Alt Dest";

    private readonly BlazorAppFixture _fx;

    public BusyRetargetUiTests(BlazorAppFixture fx) => _fx = fx;

    [Fact]
    public async Task Changing_the_destination_of_a_pipeline_with_a_running_job_shows_the_busy_message()
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var api = context.APIRequest;
        var created = await api.PostAsync("/api/connections", new APIRequestContextOptions
        {
            Data = JsonSerializer.Serialize(new Connection
            {
                Id = OtherDestId, Name = OtherDestName, Role = ConnectionRole.Destination, Type = "sqlserver",
                Config = new Dictionary<string, string?> { ["host"] = "bogus" },
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/json" },
        });
        Assert.True(created.Ok, $"POST /api/connections → {created.Status}");

        try
        {
            var page = await context.NewPageAsync();
            await page.GotoInteractiveAsync("/pipelines");
            await page.GetByTestId($"actions-{BlazorAppFixture.QueuePipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 30000 });
            await page.GetByTestId($"edit-{BlazorAppFixture.QueuePipelineId}").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.GetByTestId("pipe-dest").ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.FluentOption(OtherDestName).ClickAsync(new LocatorClickOptions { Timeout = 15000 });
            await page.GetByTestId("pipe-save").ClickAsync();

            await Assertions.Expect(page.GetByText("This pipeline has a job running: wait for it to finish or cancel it before changing its source, its destination or what to do with rows deleted in F&O.").First)
                .ToBeVisibleAsync(new LocatorAssertionsToBeVisibleOptions { Timeout = 15000 });
            var pipeline = await api.GetAsync($"/api/pipelines/{BlazorAppFixture.QueuePipelineId}");
            Assert.Equal("conn-dst-ui", JsonDocument.Parse(await pipeline.TextAsync()).RootElement.GetProperty("destinationId").GetString());
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/connections/{OtherDestId}");
            await context.CloseAsync();
        }
    }
}
