using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Sluice.Portal.Tests;

// S2: UseHsts iba antes que UseForwardedHeaders, así que detrás del proxy la petición seguía siendo
// http al llegar a HSTS y la cabecera no se enviaba nunca.
public class HstsBehindProxyTests
{
    private sealed class ProductionFactory : TestWebApplicationFactoryBase
    {
        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["UI_API_KEY"] = "ui-test-key-long-enough-for-production-0123",
            ["KNOWN_PROXIES"] = "10.0.0.5",
            ["DATA_DIR"] = Path.Combine(Path.GetTempPath(), "sluice-hsts-tests", Guid.NewGuid().ToString("N")),
        };

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Production");
        }
    }

    [Fact]
    public async Task Https_from_a_known_proxy_gets_the_hsts_header()
    {
        using var factory = new ProductionFactory();

        var context = await factory.Server.SendAsync(c =>
        {
            c.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
            c.Request.Method = HttpMethods.Get;
            c.Request.Scheme = "http";
            // HSTS excluye localhost: hace falta un host real.
            c.Request.Host = new HostString("sluice.example.com");
            c.Request.Path = "/health";
            c.Request.Headers["X-Forwarded-Proto"] = "https";
        });

        Assert.True(context.Response.Headers.ContainsKey("Strict-Transport-Security"));
    }
}
