using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Sluice.Portal.Tests;

// Rotar UI_API_KEY y reiniciar no cerraba las sesiones: la cookie obtenida con la clave anterior
// (filtrada) seguía valiendo hasta caducar. Se arranca la app con la clave A, se inicia sesión, se
// para y se vuelve a arrancar sobre el mismo DATA_DIR.
public sealed class UiKeyRotationTests : IDisposable
{
    private const string KeyA = "rotation-test-key-a";
    private const string KeyB = "rotation-test-key-b";
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-key-rotation", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows puede tener aún un fichero abierto: el temp es efímero.
        }
    }

    [Fact]
    public async Task Restarting_with_another_ui_key_rejects_cookies_issued_with_the_previous_one()
    {
        string cookie;
        using (var first = new KeyFactory(_dataDir, KeyA))
        {
            var client = first.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            var login = await client.PostAsJsonAsync("/auth/login", new { Key = KeyA });
            cookie = login.Headers.GetValues("Set-Cookie").First().Split(';')[0];
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/status", cookie));
        }

        // Control: reiniciar con la misma clave conserva la sesión.
        using (var sameKey = new KeyFactory(_dataDir, KeyA))
        {
            var client = sameKey.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, "/api/status", cookie));
        }

        using (var rotated = new KeyFactory(_dataDir, KeyB))
        {
            var client = rotated.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
            Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync(client, "/api/status", cookie));

            var page = new HttpRequestMessage(HttpMethod.Get, "/");
            page.Headers.Add("Cookie", cookie);
            var response = await client.SendAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("/login", response.Headers.Location?.ToString());
        }
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path, string cookie)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("Cookie", cookie);
        return (await client.SendAsync(request)).StatusCode;
    }

    // Fábrica propia: TestWebApplicationFactoryBase borra DATA_DIR al disponerse, y aquí el
    // "reinicio" necesita conservarlo.
    private sealed class KeyFactory(string dataDir, string uiKey) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("UI_API_KEY", uiKey);
            builder.UseSetting("DATA_DIR", dataDir);
            builder.ConfigureTestServices(services => services.AddSingleton<Sluice.Portal.Services.IDiskSpaceProbe>(new Fakes.FixedDiskSpaceProbe()));
        }

        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            client.DefaultRequestHeaders.Add(Sluice.Portal.Middleware.ApiCrossSiteGuardMiddleware.ClientHeader, "tests");
        }
    }
}
