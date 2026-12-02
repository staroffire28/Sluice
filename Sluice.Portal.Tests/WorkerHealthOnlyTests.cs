using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace Sluice.Portal.Tests;

// S1: cada worker servía la UI y /api con UI_API_KEY y su propia sesión en memoria (un logout no
// lo revocaba, y el límite de intentos de login se multiplicaba por worker). Un worker solo responde
// /health, y por eso no necesita la clave.
public class WorkerHealthOnlyTests
{
    private sealed class WorkerFactory : TestWebApplicationFactoryBase
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["EXECUTION_MODE"] = "distributed",
            ["WORKER_STAGE"] = "ingest",
            ["DATA_DIR"] = Path.Combine(Path.GetTempPath(), "sluice-worker-health", Guid.NewGuid().ToString("N")),
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Production");
        }
    }

    [Fact]
    public async Task A_worker_starts_without_the_ui_key_and_only_answers_health()
    {
        using var factory = new WorkerFactory();
        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        foreach (var path in new[] { "/", "/login", "/api/pipelines", "/api/status", "/health/ready" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        }
    }
}
