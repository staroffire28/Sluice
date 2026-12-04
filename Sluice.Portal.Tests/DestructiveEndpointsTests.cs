using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Las rutas que borran o lanzan trabajo, por HTTP: un pipeline ocupado es un 409 (no una petición
// inválida), una ruta fuera del pipeline no se sirve y nada responde sin sesión.
public sealed class DestructiveEndpointsTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public DestructiveEndpointsTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateAuthenticatedClient();
    }

    [Theory]
    [InlineData("reset?truncateSql=false")]
    [InlineData("run")]
    [InlineData("reconcile")]
    [InlineData("diff")]
    [InlineData("compare-values")]
    [InlineData("reload-from-parquet")]
    public async Task A_busy_pipeline_answers_409(string action)
    {
        var pipelineId = await CreatePipelineAsync($"pipe-busy-{action.Split('?')[0]}");
        StartRunningJob(pipelineId);

        var response = await _client.PostAsync($"/api/pipelines/{pipelineId}/{action}", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Retrying_a_failed_job_while_another_one_runs_answers_409()
    {
        var pipelineId = await CreatePipelineAsync("pipe-busy-retry");
        var jobs = _factory.Services.GetRequiredService<IJobService>();
        jobs.Create(new Job { Id = "job-busy-retry-failed", PipelineId = pipelineId, Type = JobType.Incremental, Status = JobStatus.Error, FinishedAt = DateTimeOffset.UtcNow });
        StartRunningJob(pipelineId);

        var response = await _client.PostAsync("/api/jobs/job-busy-retry-failed/retry", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    // Borrar el pipeline con ?wipe=true bajo un job en curso dejaría al job sin pipeline: 409 y
    // el pipeline sigue ahí.
    [Fact]
    public async Task Deleting_a_busy_pipeline_with_wipe_answers_409_and_keeps_it()
    {
        var pipelineId = await CreatePipelineAsync("pipe-busy-delete");
        StartRunningJob(pipelineId);

        var response = await _client.DeleteAsync($"/api/pipelines/{pipelineId}?wipe=true");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/pipelines/{pipelineId}")).StatusCode);
    }

    [Fact]
    public async Task Deleting_a_parquet_of_a_busy_pipeline_answers_409_and_keeps_it()
    {
        var pipelineId = await CreatePipelineAsync("pipe-busy-parquet");
        var file = SeedParquet($"{pipelineId}/account.parquet");
        StartRunningJob(pipelineId);

        var response = await _client.DeleteAsync($"/api/pipelines/{pipelineId}/parquet?path={Uri.EscapeDataString($"{pipelineId}/account.parquet")}");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True(File.Exists(file));
    }

    // D4: con la retención de origen borrando de verdad, el reset por API sin acknowledgeHistoryLoss
    // es un 409 que explica qué se pierde y no borra nada; con el parámetro, resetea.
    [Fact]
    public async Task Resetting_with_purging_retention_needs_acknowledgeHistoryLoss()
    {
        var pipelineId = await CreatePipelineAsync("pipe-reset-history");
        var file = SeedParquet($"{pipelineId}/account.parquet");
        var settingsPath = Path.Combine(_factory.Services.GetRequiredService<IOptions<AppOptions>>().Value.DataDir, "settings.json");
        var original = File.Exists(settingsPath) ? await File.ReadAllTextAsync(settingsPath) : null;
        try
        {
            await File.WriteAllTextAsync(settingsPath, "{\"sourceSnapshotRetentionDays\": 30, \"sourceSnapshotRetentionDryRun\": false}");

            var rejected = await _client.PostAsync($"/api/pipelines/{pipelineId}/reset?truncateSql=false", null);

            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            Assert.Contains("acknowledgeHistoryLoss=true", await rejected.Content.ReadAsStringAsync());
            Assert.True(File.Exists(file));

            var accepted = await _client.PostAsync($"/api/pipelines/{pipelineId}/reset?truncateSql=false&acknowledgeHistoryLoss=true", null);

            Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
            Assert.False(File.Exists(file));
        }
        finally
        {
            if (original is null)
            {
                File.Delete(settingsPath);
            }
            else
            {
                await File.WriteAllTextAsync(settingsPath, original);
            }
        }
    }

    // Los reportes son de lectura: un job en curso no los bloquea.
    [Fact]
    public async Task Reports_are_served_while_a_job_runs()
    {
        var pipelineId = await CreatePipelineAsync("pipe-busy-reports");
        _factory.Services.GetRequiredService<ReportStore>().SaveReconcile(new ReconcileReport
        {
            Id = "report-busy-reports",
            PipelineId = pipelineId,
            JobId = "job-busy-reports-old",
        });
        StartRunningJob(pipelineId);

        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync($"/api/pipelines/{pipelineId}/reports/reconcile")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/pipelines/{pipelineId}/reports/diff")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/api/pipelines/{pipelineId}/reports/values")).StatusCode);
    }

    // El fichero de fuera existe en el mismo almacén: si la ruta se resolviera, se descargaría.
    [Theory]
    [InlineData("pipe-download-up", "../otro/x.parquet")]
    [InlineData("pipe-download-in", "pipe-download-in/../otro/x.parquet")]
    public async Task Downloading_a_path_outside_the_pipeline_answers_404(string pipelineId, string path)
    {
        await CreatePipelineAsync(pipelineId);
        SeedParquet("otro/x.parquet");
        SeedParquet($"{pipelineId}/account.parquet");

        var inside = await _client.GetAsync($"/api/pipelines/{pipelineId}/parquet/download?path={Uri.EscapeDataString($"{pipelineId}/account.parquet")}");
        var outside = await _client.GetAsync($"/api/pipelines/{pipelineId}/parquet/download?path={Uri.EscapeDataString(path)}");

        Assert.Equal(HttpStatusCode.OK, inside.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
    }

    [Theory]
    [InlineData("POST", "/api/pipelines/pipe-anon/reset?truncateSql=true")]
    [InlineData("DELETE", "/api/pipelines/pipe-anon?wipe=true")]
    [InlineData("DELETE", "/api/pipelines/pipe-anon/parquet?path=pipe-anon%2Faccount.parquet")]
    [InlineData("POST", "/api/pipelines/pipe-anon/run")]
    [InlineData("POST", "/api/pipelines/pipe-anon/reconcile")]
    [InlineData("POST", "/api/pipelines/pipe-anon/diff")]
    [InlineData("POST", "/api/pipelines/pipe-anon/compare-values")]
    [InlineData("POST", "/api/pipelines/pipe-anon/reload-from-parquet")]
    [InlineData("DELETE", "/api/pipelines/pipe-anon/queue")]
    [InlineData("PUT", "/api/pipelines/pipe-anon")]
    [InlineData("POST", "/api/pipelines")]
    [InlineData("POST", "/api/jobs/job-anon/retry")]
    [InlineData("DELETE", "/api/connections/conn-anon")]
    [InlineData("PUT", "/api/connections/conn-anon")]
    [InlineData("POST", "/api/connections")]
    [InlineData("POST", "/api/connections/conn-anon/test")]
    [InlineData("GET", "/api/pipelines/pipe-anon/parquet/download?path=pipe-anon%2Faccount.parquet")]
    public async Task Destructive_routes_answer_401_without_a_session(string method, string url)
    {
        var anonymous = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method is "POST" or "PUT")
        {
            request.Content = JsonContent.Create(new { });
        }

        var response = await anonymous.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Origen ADLS con el parquet en el volumen del portal (DATA_DIR/parquet), para poder sembrar
    // ficheros sin cuenta de almacenamiento.
    private async Task<string> CreatePipelineAsync(string pipelineId)
    {
        var source = await _client.PostAsJsonAsync("/api/connections", new Connection
        {
            Id = $"src-{pipelineId}",
            Name = $"src-{pipelineId}",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new Dictionary<string, string?> { [AdlsClientFactory.ParquetStorageKey] = AdlsClientFactory.PortalParquetStorage },
        });
        source.EnsureSuccessStatusCode();
        var destination = await _client.PostAsJsonAsync("/api/connections", new Connection
        {
            Id = $"dst-{pipelineId}",
            Name = $"dst-{pipelineId}",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = new Dictionary<string, string?>(),
        });
        destination.EnsureSuccessStatusCode();
        var pipeline = await _client.PostAsJsonAsync("/api/pipelines", new Pipeline
        {
            Id = pipelineId,
            Name = pipelineId,
            SourceId = $"src-{pipelineId}",
            DestinationId = $"dst-{pipelineId}",
        });
        pipeline.EnsureSuccessStatusCode();
        return pipelineId;
    }

    private void StartRunningJob(string pipelineId) =>
        _factory.Services.GetRequiredService<IJobService>().Create(new Job
        {
            Id = $"job-running-{pipelineId}",
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
        });

    private string SeedParquet(string blobPath)
    {
        var dataDir = _factory.Services.GetRequiredService<IOptions<AppOptions>>().Value.DataDir;
        var file = Path.Combine(dataDir, "parquet", blobPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, [1, 2, 3]);
        return file;
    }
}
