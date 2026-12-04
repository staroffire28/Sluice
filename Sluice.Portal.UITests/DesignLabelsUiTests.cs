using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// Diseño: el tipo de conexión con nombre legible, el Panel sin la cifra de ADLS con un origen
// local, el singular en el resumen del detalle de un job y el modo del login fuera de la animación.
[Collection("blazor-ui")]
public sealed class DesignLabelsUiTests
{
    private readonly BlazorAppFixture _fx;

    public DesignLabelsUiTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("/sources", "UI Source", "ADLS Gen2")]
    [InlineData("/destinations", "UI Dest", "SQL Server")]
    public async Task Connection_type_has_a_readable_name(string route, string name, string type)
    {
        var page = await NewPageAsync("en");
        await page.GotoInteractiveAsync(route);

        // Segunda columna: el tipo (en Destinos, la tercera dice la versión de SQL Server).
        var row = page.GetByRole(AriaRole.Row).Filter(new LocatorFilterOptions { HasText = name }).First;
        await Assertions.Expect(row.GetByRole(AriaRole.Gridcell).Nth(1)).ToHaveTextAsync(type, new() { Timeout = 15000 });
        await page.AssertNoBlazorErrorsAsync();
    }

    [Fact]
    public async Task Dashboard_hides_adls_storage_for_a_local_source()
    {
        const string connectionId = "conn-dash-local";
        const string pipelineId = "pipe-dash-local";
        const string pipelineName = "Dashboard Local";
        var page = await NewPageAsync("en");
        var api = page.Context.APIRequest;
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = "Dashboard Local Source",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = "c" },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        try
        {
            await page.GotoInteractiveAsync("/");
            await page.GetByTestId("dashboard-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption("UI Pipeline").ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("dashboard-storage")).ToBeVisibleAsync(new() { Timeout = 15000 });

            await page.GetByTestId("dashboard-pipeline").ClickAsync();
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("dashboard-storage")).ToHaveCountAsync(0, new() { Timeout = 15000 });
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
        }
    }

    // Un job terminado cuyo ingest procesó un solo snapshot: "1 snapshot procesado", no
    // "1 snapshots procesados".
    [Fact]
    public async Task Job_detail_summary_uses_the_singular()
    {
        const string jobId = "job-ui-one-snapshot";
        const string pipelineId = "pipe-ui-one-snapshot";
        var start = DateTimeOffset.UtcNow.AddMinutes(-10);
        var job = new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Ok,
            StartedAt = start,
            FinishedAt = start.AddMinutes(2),
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "done", ["reconcile"] = "done" },
            StageTimings = new Dictionary<string, StageTiming> { ["ingest"] = new() { StartedAt = start, FinishedAt = start.AddMinutes(1) } },
            Events = [new JobEvent { At = start.AddSeconds(30), Message = "Ingest stage started." }],
        };
        var jobPath = Path.Combine(_fx.DataDir, "jobs", jobId + ".json");
        var progressPath = Path.Combine(_fx.DataDir, pipelineId, "runs", jobId, "progress.json");
        Directory.CreateDirectory(Path.GetDirectoryName(progressPath)!);
        await File.WriteAllTextAsync(jobPath, JsonSerializer.Serialize(job, JsonDefaults.Options));
        await File.WriteAllTextAsync(progressPath, JsonSerializer.Serialize(new JobProgress
        {
            JobId = jobId,
            Stage = "ingest",
            Steps = new Dictionary<string, StepProgress>
            {
                [JobStepCatalog.Snapshots] = new() { Status = "done", StartedAt = start, FinishedAt = start.AddMinutes(1), Done = 1, Total = 1 },
            },
        }, JsonDefaults.Options));
        try
        {
            var page = await NewPageAsync("es");
            await page.GotoInteractiveAsync($"/jobs/{jobId}");

            await Assertions.Expect(page.GetByTestId("timeline-group-ingest")).ToContainTextAsync("1 snapshot procesado", new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("timeline-group-ingest")).Not.ToContainTextAsync("snapshots");
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(jobPath);
            Directory.Delete(Path.Combine(_fx.DataDir, pipelineId), recursive: true);
        }
    }

    // El modo ("Modo local") va arriba, junto a la marca, y no abajo sobre las barras de la animación.
    [Fact]
    public async Task Login_mode_sits_next_to_the_brand()
    {
        var context = await _fx.Browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = _fx.BaseUrl, ViewportSize = new() { Width = 1366, Height = 768 } });
        var page = await context.NewPageAsync();
        await page.GotoAsync("/login");

        var meta = await page.Locator(".landing__meta").BoundingBoxAsync();
        var pitch = await page.Locator(".landing__pitch").BoundingBoxAsync();
        Assert.NotNull(meta);
        Assert.NotNull(pitch);
        Assert.True(meta.Y + meta.Height <= pitch.Y, $"El modo acaba en y={meta.Y + meta.Height} y el texto empieza en y={pitch.Y}.");
    }

    private async Task<IPage> NewPageAsync(string culture)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        return page;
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
