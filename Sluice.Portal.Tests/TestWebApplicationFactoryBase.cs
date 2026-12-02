using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Sluice.Portal.Tests;

public abstract class TestWebApplicationFactoryBase : WebApplicationFactory<Program>
{
    private string? _dataDir;

    protected abstract IReadOnlyDictionary<string, string?> Settings { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Settings arma un DATA_DIR nuevo en cada lectura: se lee una vez y se recuerda para borrarlo.
        var settings = Settings;
        _dataDir = settings.GetValueOrDefault("DATA_DIR");
        foreach (var (key, value) in settings)
        {
            builder.UseSetting(key, value);
        }

        // El disco real de la máquina de tests no decide /health ni las alertas: sobrado por defecto (un
        // test que lo necesite lo sustituye en su ConfigureTestServices, que va después).
        builder.ConfigureTestServices(services => services.AddSingleton<Sluice.Portal.Services.IDiskSpaceProbe>(new Fakes.FixedDiskSpaceProbe()));
        builder.ConfigureTestServices(ConfigureTestServices);
    }

    // Los tests llaman a /api como un cliente de la API: con la cabecera que pide el guard anti-CSRF.
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(Sluice.Portal.Middleware.ApiCrossSiteGuardMiddleware.ClientHeader, "tests");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _dataDir is not null && Directory.Exists(_dataDir))
        {
            try
            {
                Directory.Delete(_dataDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows puede tener aún un fichero abierto: el temp es efímero.
            }
        }
    }

    protected virtual void ConfigureTestServices(IServiceCollection services)
    {
    }
}