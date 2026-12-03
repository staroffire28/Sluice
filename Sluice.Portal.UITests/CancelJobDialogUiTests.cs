using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// U3: en "Cancelar job" el botón que cancela no se llama "Cancelar" (en el resto de diálogos es el
// que descarta) y el que descarta no cancela. Se comprueba en los tres sitios que lo abren
// (Jobs, Panel y detalle del job) sobre un job propio, en curso, de un pipeline propio, para no
// tocar los jobs sembrados que usan otros tests; cancelarlo de verdad basta en uno (el detalle).
[Collection("blazor-ui")]
public sealed class CancelJobDialogUiTests
{
    private readonly BlazorAppFixture _fx;

    public CancelJobDialogUiTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es", "Cancelar", "Cancelar job", "Seguir ejecutando")]
    [InlineData("en", "Cancel", "Cancel job", "Keep running")]
    public async Task Cancel_job_dialog_names_its_buttons_and_only_the_primary_cancels(string culture, string open, string confirm, string keep)
    {
        var context = await _fx.NewAuthenticatedContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
        var api = context.APIRequest;
        var connectionId = $"conn-u3-{culture}";
        var pipelineId = $"pipe-u3-{culture}";
        var pipelineName = $"U3 Cancel {culture}";
        var jobId = $"job-u3-cancel-{culture}";
        var jobPath = Path.Combine(_fx.DataDir, "jobs", jobId + ".json");
        await PostJsonAsync(api, "/api/connections", new Connection
        {
            Id = connectionId,
            Name = $"U3 Local {culture}",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = "c" },
        });
        await PostJsonAsync(api, "/api/pipelines", new Pipeline { Id = pipelineId, Name = pipelineName, SourceId = connectionId, DestinationId = "conn-dst-ui", Enabled = false });
        File.WriteAllText(jobPath, JsonSerializer.Serialize(new Job
        {
            Id = jobId,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        }, JsonDefaults.Options));
        try
        {
            // Jobs: la acción del menú de la fila.
            await page.GotoInteractiveAsync("/jobs");
            await page.GetByTestId($"job-actions-{jobId}").ClickAsync(new() { Timeout = 15000 });
            await page.Locator("fluent-menu-item:visible").Filter(new() { HasTextRegex = Exact(open) }).ClickAsync(new() { Timeout = 15000 });
            await KeepRunningAsync(page, open, confirm, keep, jobPath);

            // Panel: el job activo del pipeline elegido.
            await page.GotoInteractiveAsync("/");
            await page.GetByTestId("dashboard-pipeline").ClickAsync(new() { Timeout = 15000 });
            await page.FluentOption(pipelineName).ClickAsync(new() { Timeout = 15000 });
            var card = page.GetByTestId("dashboard-job");
            await Assertions.Expect(card).ToContainTextAsync(pipelineName, new() { Timeout = 15000 });
            await card.Locator("fluent-button").Filter(new() { HasTextRegex = Exact(open) }).ClickAsync(new() { Timeout = 15000 });
            await KeepRunningAsync(page, open, confirm, keep, jobPath);

            // Detalle: descartar no cancela; el primario sí.
            await page.GotoInteractiveAsync($"/jobs/{jobId}");
            await page.GetByTestId("cancel-job").ClickAsync(new() { Timeout = 15000 });
            await KeepRunningAsync(page, open, confirm, keep, jobPath);

            await page.GetByTestId("cancel-job").ClickAsync(new() { Timeout = 15000 });
            await page.DialogButton(confirm).ClickAsync(new() { Timeout = 15000 });
            await Assertions.Expect(page.GetByTestId("cancel-job")).ToHaveCountAsync(0, new() { Timeout = 15000 });
            Assert.Equal(JobStatus.Cancelled, ReadStatus(jobPath));
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            File.Delete(jobPath);
            await api.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=false");
            await api.DeleteAsync($"/api/connections/{connectionId}");
        }
    }

    // El diálogo abierto lleva las etiquetas nuevas (ninguno se llama como el botón que lo abrió);
    // descartar lo cierra y el job sigue en curso.
    private static async Task KeepRunningAsync(IPage page, string open, string confirm, string keep, string jobPath)
    {
        await Assertions.Expect(page.DialogButton(confirm)).ToBeVisibleAsync(new() { Timeout = 15000 });
        await Assertions.Expect(page.DialogButton(keep)).ToBeVisibleAsync();
        await Assertions.Expect(page.DialogButton(open)).ToHaveCountAsync(0);

        await page.DialogButton(keep).ClickAsync();
        await Assertions.Expect(page.DialogButton(keep)).ToHaveCountAsync(0, new() { Timeout = 15000 });
        Assert.Equal(JobStatus.Running, ReadStatus(jobPath));
    }

    private static JobStatus ReadStatus(string jobPath) =>
        JsonSerializer.Deserialize<Job>(File.ReadAllText(jobPath), JsonDefaults.Options)!.Status;

    private static System.Text.RegularExpressions.Regex Exact(string text) =>
        new($@"^\s*{System.Text.RegularExpressions.Regex.Escape(text)}\s*$");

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
