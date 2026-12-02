using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Sluice.Portal.Components.Shared;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// F4: /health dice, solo con un indicador, que hay un pipeline o una conexión cuyo fichero no se
// puede leer (desaparece de la UI y el scheduler no lo ejecuta). Sigue siendo 200 y un job ilegible
// no lo degrada.
public sealed class HealthUnreadableConfigTests
{
    private sealed class Factory : ApiWebApplicationFactory
    {
        public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "sluice-health-config", Guid.NewGuid().ToString("N"));

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings) { ["DATA_DIR"] = DataDir };

        // Un JSON inválido sin tocar desde hace 5 min: confirmado en cuanto un listado lo ve.
        public void SeedCorrupt(string folder, string name)
        {
            var path = Path.Combine(DataDir, folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ no es json");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetHealthAsync(Factory factory)
    {
        var response = await factory.CreateClient().GetAsync("/health");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Sin_ficheros_ilegibles_config_ok()
    {
        using var factory = new Factory();
        factory.Services.GetRequiredService<PipelineStore>().ListAll();

        var (status, body) = await GetHealthAsync(factory);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("config").GetString());
    }

    [Fact]
    public async Task Pipeline_ilegible_confirmado_devuelve_degraded_con_200()
    {
        using var factory = new Factory();
        factory.SeedCorrupt("pipelines", "ventas.json");
        factory.Services.GetRequiredService<PipelineStore>().ListAll();

        var (status, body) = await GetHealthAsync(factory);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("degraded", json.GetProperty("status").GetString());
        Assert.Equal("unreadable", json.GetProperty("config").GetString());
        Assert.Equal("ok", json.GetProperty("scheduler").GetString());
        Assert.DoesNotContain(factory.DataDir, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no es json", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Common.Health.Reason.ConfigUnreadable"], HealthPill.DegradedReasons(body));
    }

    [Fact]
    public async Task Conexion_ilegible_confirmada_devuelve_degraded()
    {
        using var factory = new Factory();
        factory.SeedCorrupt("connections", "origen.json");
        factory.Services.GetRequiredService<ConnectionStore>().ListAll();

        var (_, body) = await GetHealthAsync(factory);

        Assert.Equal("unreadable", JsonDocument.Parse(body).RootElement.GetProperty("config").GetString());
    }

    [Fact]
    public async Task Job_ilegible_no_degrada()
    {
        using var factory = new Factory();
        factory.SeedCorrupt("jobs", "job-roto.json");
        factory.Services.GetRequiredService<JobStore>().ListIndex();

        var (status, body) = await GetHealthAsync(factory);

        var json = JsonDocument.Parse(body).RootElement;
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("config").GetString());
    }
}
