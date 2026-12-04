using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Auth;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// Por API, la auditoría firma con el canal "api" y el hash corto de la sesión, nunca con el token.
public sealed class AuditApiTests : IClassFixture<ApiWebApplicationFactory>
{
    private readonly ApiWebApplicationFactory _factory;

    public AuditApiTests(ApiWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task A_rejected_run_by_api_is_recorded_with_the_api_channel_and_no_token()
    {
        var (client, token) = await LoginAsync();

        var response = await client.PostAsync("/api/pipelines/pipe-api-audit/run", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var entry = Assert.Single(Entries("pipe-api-audit"));
        AssertApiActor(entry, token);
        Assert.Equal(("pipeline.run", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    [Fact]
    public async Task Removing_from_an_empty_queue_by_api_is_recorded_as_rejected()
    {
        var (client, token) = await LoginAsync();

        var response = await client.DeleteAsync("/api/pipelines/pipe-api-queue/queue");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var entry = Assert.Single(Entries("pipe-api-queue"));
        AssertApiActor(entry, token);
        Assert.Equal(("pipeline.queue.removed", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    [Fact]
    public async Task Creating_a_connection_by_api_is_recorded_with_the_api_channel()
    {
        var (client, token) = await LoginAsync();

        var response = await client.PostAsJsonAsync("/api/connections", new Connection
        {
            Id = "conn-api-audit",
            Name = "Origen por API",
            Role = ConnectionRole.Source,
            Type = "local",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var entry = Assert.Single(EntriesFor(e => e.Target == "conn-api-audit"));
        AssertApiActor(entry, token);
        Assert.Equal(("connection.create", AuditOutcome.Ok), (entry.Action, entry.Outcome));
    }

    [Fact]
    public async Task Deleting_a_missing_pipeline_by_api_is_recorded_as_rejected()
    {
        var (client, token) = await LoginAsync();

        var response = await client.DeleteAsync("/api/pipelines/pipe-api-delete?wipe=false");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var entry = Assert.Single(Entries("pipe-api-delete"));
        AssertApiActor(entry, token);
        Assert.Equal(("pipeline.delete", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    // Cada intento de login queda (nunca la clave): el correcto y el de clave incorrecta, por API.
    [Fact]
    public async Task Login_attempts_are_recorded_without_the_key()
    {
        const string wrongKey = "clave-equivocada-audit";
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/auth/login", new { Key = wrongKey })).StatusCode);
        await LoginAsync();

        var logins = EntriesFor(e => e.Action == "auth.login");
        Assert.Contains(logins, e => e.Outcome == AuditOutcome.Rejected && e.Message.Contains("clave incorrecta") && e.Channel == "api");
        Assert.Contains(logins, e => e.Outcome == AuditOutcome.Ok && e.Channel == "api");
        Assert.All(logins, e => Assert.DoesNotContain(wrongKey, JsonSerializer.Serialize(e, JsonDefaults.Options)));
        Assert.All(logins, e => Assert.DoesNotContain(ApiWebApplicationFactory.UiKey, JsonSerializer.Serialize(e, JsonDefaults.Options)));
    }

    // El formulario de login es la UI; sin token antiforgery se rechaza y queda.
    [Fact]
    public async Task A_form_login_without_antiforgery_is_recorded_as_rejected_from_the_ui()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "cualquiera-csrf-audit" }));

        Assert.Contains(
            EntriesFor(e => e.Action == "auth.login"),
            e => e.Outcome == AuditOutcome.Rejected && e.Channel == "ui" && e.Message.Contains("antiforgery"));
    }

    // Sin token antiforgery el logout no cierra la sesión, y queda con el hash de esa sesión.
    [Fact]
    public async Task A_logout_without_antiforgery_is_recorded_as_rejected_with_the_session()
    {
        var (client, token) = await LoginAsync();

        var response = await client.PostAsync("/auth/logout", null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var entry = EntriesFor(e => e.Action == "auth.logout" && e.Outcome == AuditOutcome.Rejected).First();
        Assert.Equal("ui", entry.Channel);
        Assert.Matches("s:[0-9a-f]{8}$", entry.Client);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(entry, JsonDefaults.Options));
    }

    private static void AssertApiActor(ActivityLogEntry entry, string token)
    {
        Assert.Equal("user", entry.Source);
        Assert.Equal("api", entry.Channel);
        Assert.Matches("s:[0-9a-f]{8}$", entry.Client);
        Assert.DoesNotContain(token, JsonSerializer.Serialize(entry, JsonDefaults.Options));
    }

    private List<ActivityLogEntry> Entries(string pipelineId) => EntriesFor(e => e.PipelineId == pipelineId);

    private List<ActivityLogEntry> EntriesFor(Func<ActivityLogEntry, bool> match) =>
        _factory.Services.GetRequiredService<IActivityLog>()
            .Query(new ActivityLogFilter())
            .Where(match)
            .ToList();

    // Sin el manejo de cookies del cliente, para conocer el token de sesión y comprobar que no se registra.
    private async Task<(HttpClient Client, string Token)> LoginAsync()
    {
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        var login = await client.PostAsJsonAsync("/auth/login", new { Key = ApiWebApplicationFactory.UiKey });
        var cookie = login.Headers.GetValues("Set-Cookie")
            .Single(c => c.StartsWith(AuthConstants.SessionCookieName + "=", StringComparison.Ordinal));
        var token = cookie.Split(';')[0][(AuthConstants.SessionCookieName.Length + 1)..];
        client.DefaultRequestHeaders.Add("Cookie", $"{AuthConstants.SessionCookieName}={token}");
        return (client, token);
    }
}
