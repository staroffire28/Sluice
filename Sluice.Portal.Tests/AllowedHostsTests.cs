using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// S2: con AUTH_MODE=none una web cuyo dominio pasa a resolver a la IP del portal (DNS rebinding) leía y
// escribía /api, porque para el navegador era "same-origin". Esa petición llega siempre con el nombre del
// atacante en Host, nunca como localhost ni como IP: el portal rechaza los nombres que no conoce.
public class AllowedHostsTests
{
    private const string ProxyIp = "10.0.0.5";

    private sealed class Factory(string authMode, string? allowedHosts) : TestWebApplicationFactoryBase
    {
        public CapturingLoggerProvider Logs { get; } = new();

        protected override IReadOnlyDictionary<string, string?> Settings
        {
            get
            {
                var settings = new Dictionary<string, string?>
                {
                    ["AUTH_MODE"] = authMode,
                    ["KNOWN_PROXIES"] = ProxyIp,
                    ["DATA_DIR"] = Path.Combine(Path.GetTempPath(), "sluice-allowed-hosts-tests", Guid.NewGuid().ToString("N")),
                };
                if (authMode == "key")
                {
                    settings["UI_API_KEY"] = "ui-test-key";
                }

                if (allowedHosts is not null)
                {
                    settings["ALLOWED_HOSTS"] = allowedHosts;
                }

                return settings;
            }
        }

        protected override void ConfigureTestServices(IServiceCollection services) =>
            services.AddSingleton<ILoggerProvider>(Logs);
    }

    private static async Task<(int Status, string Body)> Send(
        Factory factory,
        string host,
        string path,
        string method = "GET",
        string remoteIp = "127.0.0.1",
        string? forwardedHost = null)
    {
        var context = await factory.Server.SendAsync(c =>
        {
            c.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            c.Request.Method = method;
            c.Request.Scheme = "http";
            c.Request.Host = new HostString(host);
            c.Request.Path = path;
            c.Request.Headers[Sluice.Portal.Middleware.ApiCrossSiteGuardMiddleware.ClientHeader] = "tests";
            if (forwardedHost is not null)
            {
                c.Request.Headers["X-Forwarded-Host"] = forwardedHost;
            }

            if (method == "POST")
            {
                c.Request.ContentType = "application/json";
                c.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("{}"));
            }
        });

        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static void AssertRejected((int Status, string Body) response)
    {
        Assert.Equal(400, response.Status);
        Assert.Contains("ALLOWED_HOSTS", response.Body);
    }

    private static void AssertNotRejected((int Status, string Body) response) =>
        Assert.DoesNotContain("ALLOWED_HOSTS", response.Body);

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("localhost:58472")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.1:58472")]
    [InlineData("[::1]")]
    [InlineData("[::1]:8080")]
    [InlineData("10.0.0.20")]
    public async Task Open_mode_accepts_localhost_and_ip_literals(string host)
    {
        using var factory = new Factory("none", null);

        Assert.Equal(200, (await Send(factory, host, "/health")).Status);
        Assert.Equal(200, (await Send(factory, host, "/api/status")).Status);
        // La landing: la primera página de la sesión lleva a /login.
        Assert.Equal(302, (await Send(factory, host, "/")).Status);
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:8080")]
    [InlineData("1.2.3.4.evil.example")]
    [InlineData("localhost.evil.example")]
    public async Task Open_mode_rejects_unknown_names_everywhere(string host)
    {
        using var factory = new Factory("none", null);

        AssertRejected(await Send(factory, host, "/"));
        AssertRejected(await Send(factory, host, "/login"));
        AssertRejected(await Send(factory, host, "/api/status"));
        AssertRejected(await Send(factory, host, "/api/connections", "POST"));
        AssertRejected(await Send(factory, host, "/health"));
        AssertRejected(await Send(factory, host, "/_blazor/negotiate", "POST"));
        AssertRejected(await Send(factory, host, "/favicon.png"));
    }

    [Fact]
    public async Task Open_mode_rejects_an_empty_host()
    {
        using var factory = new Factory("none", null);

        AssertRejected(await Send(factory, "", "/api/status"));
    }

    // Vacía o solo separadores (los compose la pasan como ${ALLOWED_HOSTS:-}) cuenta como no definida.
    [Theory]
    [InlineData("")]
    [InlineData(" , ,")]
    public async Task Open_mode_with_an_empty_list_still_rejects_unknown_names(string allowedHosts)
    {
        using var factory = new Factory("none", allowedHosts);

        AssertRejected(await Send(factory, "evil.example", "/api/status"));
        Assert.Equal(200, (await Send(factory, "localhost", "/api/status")).Status);
    }

    [Theory]
    [InlineData("portal.example", true)]
    [InlineData("PORTAL.EXAMPLE", true)]
    [InlineData("portal.example:443", true)]
    [InlineData("a.intra.example", true)]
    [InlineData("a.b.intra.example", true)]
    [InlineData("localhost", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("intra.example", false)]
    [InlineData("evil.example", false)]
    [InlineData("portal.example.evil.example", false)]
    [InlineData("xintra.example", false)]
    public async Task Allowed_hosts_adds_names_and_subdomain_wildcards(string host, bool accepted)
    {
        using var factory = new Factory("none", " portal.example , ,*.Intra.example ");

        var response = await Send(factory, host, "/api/status");

        if (accepted)
        {
            Assert.Equal(200, response.Status);
        }
        else
        {
            AssertRejected(response);
        }
    }

    // Con clave y sin la variable no cambia nada: el nombre llega a la autenticación de siempre.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ")]
    public async Task Key_mode_without_allowed_hosts_does_not_filter(string? allowedHosts)
    {
        using var factory = new Factory("key", allowedHosts);

        var api = await Send(factory, "evil.example", "/api/status");
        Assert.Equal(401, api.Status);
        AssertNotRejected(api);
        Assert.Equal(200, (await Send(factory, "evil.example:8080", "/health")).Status);
    }

    [Fact]
    public async Task Key_mode_with_allowed_hosts_filters()
    {
        using var factory = new Factory("key", "portal.example");

        AssertRejected(await Send(factory, "evil.example", "/api/status"));
        AssertRejected(await Send(factory, "evil.example", "/health"));
        Assert.Equal(200, (await Send(factory, "portal.example", "/health")).Status);
        Assert.Equal(200, (await Send(factory, "127.0.0.1", "/health")).Status);
        Assert.Equal(401, (await Send(factory, "portal.example", "/api/status")).Status);
    }

    // Detrás de un proxy cuenta el Host que el proxy reenvía: X-Forwarded-Host no se procesa (solo
    // X-Forwarded-For y -Proto), ni siquiera desde un proxy de confianza.
    [Fact]
    public async Task Behind_a_proxy_the_forwarded_host_header_is_ignored()
    {
        using var factory = new Factory("none", "portal.example");

        Assert.Equal(200, (await Send(factory, "portal.example", "/api/status", remoteIp: ProxyIp)).Status);
        AssertRejected(await Send(factory, "api:58472", "/api/status", remoteIp: ProxyIp, forwardedHost: "portal.example"));
        Assert.Equal(200, (await Send(factory, "portal.example", "/api/status", remoteIp: ProxyIp, forwardedHost: "evil.example")).Status);
    }

    [Fact]
    public async Task Each_rejected_host_is_logged_once()
    {
        using var factory = new Factory("none", null);

        await Send(factory, "evil.example", "/");
        await Send(factory, "evil.example:8080", "/api/status");
        await Send(factory, "EVIL.example", "/health");
        await Send(factory, "other.example", "/");
        await Send(factory, "localhost", "/health");

        var warnings = factory.Logs.Messages.Where(m => m.StartsWith("Request refused: host ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Single(warnings, m => m.Contains("evil.example", StringComparison.OrdinalIgnoreCase));
        Assert.Single(warnings, m => m.Contains("other.example", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("none", null, "only localhost and IP addresses")]
    [InlineData("none", "portal.example", "ALLOWED_HOSTS=portal.example")]
    [InlineData("key", "portal.example", "ALLOWED_HOSTS=portal.example")]
    [InlineData("key", null, "host filter off")]
    public async Task Startup_logs_the_host_rule_in_force(string authMode, string? allowedHosts, string expected)
    {
        using var factory = new Factory(authMode, allowedHosts);

        await Send(factory, "localhost", "/health");

        Assert.Contains(factory.Logs.Messages, m => m.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("https://portal.example")]
    [InlineData("portal.example:443")]
    [InlineData("*")]
    [InlineData("portal.*.example")]
    public void An_invalid_allowed_host_stops_startup(string allowedHosts)
    {
        using var factory = new Factory("none", allowedHosts);

        Assert.ThrowsAny<Exception>(() => factory.CreateClient());
    }
}
