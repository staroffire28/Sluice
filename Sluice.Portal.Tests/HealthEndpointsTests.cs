using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// /health y /health/ready ya no devuelven siempre {status:"ok"} a ciegas: /health valida que
// DATA_DIR sea escribible, y /health/ready además prueba conectividad ADLS/SQL por pipeline
// habilitado. Estos tests cubren el camino feliz end-to-end contra la app real (DI real).
public sealed class HealthEndpointsTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly HttpClient _client;

    public HealthEndpointsTests(ApiWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_DataDirWritable_ReturnsOk()
    {
        var response = await _client.GetAsync("/health");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", json.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Ready_NoEnabledPipelines_ReturnsOkWithEmptyPipelineList()
    {
        var response = await _client.GetAsync("/health/ready");
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("dataDir").GetString());
        Assert.Empty(json.GetProperty("pipelines").EnumerateArray());
    }

    // /health/ready es anónimo y devolvía los mensajes de excepción de SQL/ADLS (llegó a mostrar un
    // fragmento de contraseña). Ahora solo booleanos; el detalle queda en el log del servidor.
    [Fact]
    public async Task Ready_does_not_expose_error_messages()
    {
        using var factory = new ApiWebApplicationFactory();
        var api = factory.CreateAuthenticatedClient();
        await api.PostAsJsonAsync("/api/connections", new Connection
        {
            Id = "conn-src-ready", Name = "Src", Role = ConnectionRole.Source, Type = "adls",
        });
        await api.PostAsJsonAsync("/api/connections", new Connection
        {
            Id = "conn-dst-ready", Name = "Dst", Role = ConnectionRole.Destination, Type = "sqlserver",
        });
        await api.PostAsJsonAsync("/api/pipelines", new Pipeline
        {
            Id = "pipe-ready", Name = "Ready", SourceId = "conn-src-ready", DestinationId = "conn-dst-ready", Enabled = true,
        });

        var response = await factory.CreateClient().GetAsync("/health/ready");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("message", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("not configured", body, StringComparison.OrdinalIgnoreCase);
        var pipeline = Assert.Single(JsonDocument.Parse(body).RootElement.GetProperty("pipelines").EnumerateArray());
        Assert.False(pipeline.GetProperty("sqlOk").GetBoolean());
    }

    // F7: /health del orquestador dice, solo con indicadores, si el scheduler sigue sondeando y si
    // queda poco disco; "degraded" sigue siendo 200.
    [Fact]
    public async Task Health_todo_bien_devuelve_ok_con_sus_indicadores()
    {
        using var factory = new HealthFactory(FixedDiskSpaceProbe.Plenty);

        var (status, json) = await GetHealthAsync(factory);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("scheduler").GetString());
        Assert.Equal("ok", json.GetProperty("disk").GetString());
    }

    [Fact]
    public async Task Health_scheduler_parado_devuelve_degraded_con_200()
    {
        var time = new FakeTimeProvider();
        var heartbeat = new SchedulerHeartbeat(time);
        time.Advance(TimeSpan.FromMinutes(16));
        using var factory = new HealthFactory(FixedDiskSpaceProbe.Plenty, heartbeat);

        var (status, json) = await GetHealthAsync(factory);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("degraded", json.GetProperty("status").GetString());
        Assert.Equal("stale", json.GetProperty("scheduler").GetString());
        Assert.Equal("ok", json.GetProperty("disk").GetString());
    }

    [Fact]
    public async Task Health_disco_bajo_devuelve_degraded_con_200_y_sin_cifras()
    {
        using var factory = new HealthFactory(new DiskSpace(3 * DiskSpace.Gigabyte, 100 * DiskSpace.Gigabyte));

        var response = await factory.CreateClient().GetAsync("/health");
        var body = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(body).RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("degraded", json.GetProperty("status").GetString());
        Assert.Equal("ok", json.GetProperty("scheduler").GetString());
        Assert.Equal("low", json.GetProperty("disk").GetString());
        Assert.DoesNotMatch("[0-9]", body);
    }

    [Fact]
    public async Task Health_disco_desconocido_no_degrada()
    {
        using var factory = new HealthFactory(null);

        var (status, json) = await GetHealthAsync(factory);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("ok", json.GetProperty("status").GetString());
        Assert.Equal("unknown", json.GetProperty("disk").GetString());
    }

    // Como hasta ahora: sin poder escribir en DATA_DIR, 503 (aunque el disco y el scheduler estén bien).
    [Fact]
    public async Task Health_sin_escritura_en_DATA_DIR_devuelve_503()
    {
        using var factory = new HealthFactory(FixedDiskSpaceProbe.Plenty);
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

        // DATA_DIR pasa a ser un fichero: ni se crea el directorio ni se escribe en él.
        Directory.Delete(factory.DataDir, recursive: true);
        File.WriteAllText(factory.DataDir, "no es un directorio");
        try
        {
            var response = await client.GetAsync("/health");
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("error", json.GetProperty("status").GetString());
        }
        finally
        {
            File.Delete(factory.DataDir);
        }
    }

    // A1 (3c): DATA_DIR escribible pero su logs/ no (el registro de actividad, y con él la traza de
    // auditoría, no se puede escribir): la vida y la disponibilidad se ponen en rojo.
    [Fact]
    public async Task Health_y_ready_sin_escritura_en_logs_devuelven_503()
    {
        using var factory = new HealthFactory(FixedDiskSpaceProbe.Plenty);
        Directory.CreateDirectory(factory.DataDir);
        File.WriteAllText(Path.Combine(factory.DataDir, "logs"), "no es un directorio");
        var client = factory.CreateClient();

        var health = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.Equal("error", (await health.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/internal/health")).StatusCode);

        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal("error", (await ready.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("dataDir").GetString());
    }

    // Un worker no tiene scheduler: su /health no cambia aunque el disco esté bajo.
    [Fact]
    public async Task Health_de_un_worker_no_cambia()
    {
        using var factory = new WorkerHealthFactory();

        var response = await factory.CreateClient().GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", await response.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> GetHealthAsync(HealthFactory factory)
    {
        var response = await factory.CreateClient().GetAsync("/health");
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private sealed class HealthFactory(DiskSpace? disk, SchedulerHeartbeat? heartbeat = null) : ApiWebApplicationFactory
    {
        public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "sluice-health-tests", Guid.NewGuid().ToString("N"));

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings) { ["DATA_DIR"] = DataDir };

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<IDiskSpaceProbe>(new FixedDiskSpaceProbe { Space = disk });
            if (heartbeat is not null)
            {
                services.AddSingleton(heartbeat);
            }
        }
    }

    private sealed class WorkerHealthFactory : TestWebApplicationFactoryBase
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

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<IDiskSpaceProbe>(new FixedDiskSpaceProbe { Space = new DiskSpace(1, 100 * DiskSpace.Gigabyte) });
        }
    }
}
