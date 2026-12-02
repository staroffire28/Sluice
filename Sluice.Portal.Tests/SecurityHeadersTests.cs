using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Sluice.Portal.Tests;

// Decisión 5: cabeceras de seguridad (la CSP, de momento solo en modo informe) y, en /api, los
// métodos que mutan solo desde el propio origen o con la cabecera propia de los clientes de la API:
// un formulario o un fetch de otro sitio (o de un subdominio hermano) ya no actúa con la sesión.
public sealed class SecurityHeadersTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly ApiWebApplicationFactory _factory;

    public SecurityHeadersTests(ApiWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData("/login")]
    [InlineData("/health")]
    public async Task Every_response_carries_the_security_headers(string path)
    {
        var response = await _factory.CreateClient().GetAsync(path);

        Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("same-origin", response.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy-Report-Only").Single());
    }

    private HttpClient SignedInClientWithoutClientHeader()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true });
        client.PostAsJsonAsync("/auth/login", new { Key = ApiWebApplicationFactory.UiKey }).GetAwaiter().GetResult().EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Remove(ApiWebApplicationFactory.ClientHeader);
        return client;
    }

    [Fact]
    public async Task A_mutating_api_call_without_same_origin_or_the_client_header_is_refused()
    {
        var client = SignedInClientWithoutClientHeader();

        var bare = await client.PostAsync("/api/pipelines/pipe-none/reconcile", null);
        var crossSite = new HttpRequestMessage(HttpMethod.Post, "/api/pipelines/pipe-none/reconcile");
        crossSite.Headers.Add("Sec-Fetch-Site", "same-site");

        Assert.Equal(HttpStatusCode.Forbidden, bare.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(crossSite)).StatusCode);
    }

    [Fact]
    public async Task Same_origin_or_the_client_header_pass_and_reads_are_not_checked()
    {
        var client = SignedInClientWithoutClientHeader();

        var sameOrigin = new HttpRequestMessage(HttpMethod.Post, "/api/pipelines/pipe-none/reconcile");
        sameOrigin.Headers.Add("Sec-Fetch-Site", "same-origin");
        var withHeader = new HttpRequestMessage(HttpMethod.Post, "/api/pipelines/pipe-none/reconcile");
        withHeader.Headers.Add(ApiWebApplicationFactory.ClientHeader, "1");

        // Llegan al endpoint (el pipeline no existe: 400), no se quedan en el 403.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(sameOrigin)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(withHeader)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/status")).StatusCode);
    }
}
