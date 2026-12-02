using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Auth;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// Alguien sin clave no puede inundar el registro de actividad (que rota y perdería la historia de
// auditoría): los fallos de login cuentan en el limitador y solo se registran mientras el cliente no
// está bloqueado, el bloqueo se registra una vez por ventana y un logout sin sesión no deja nada.
// Cada test usa su propia app: en TestServer todas las peticiones comparten el cliente del limitador.
public sealed class LoginAuditFloodTests
{
    [Fact]
    public async Task A_flood_of_failed_logins_writes_at_most_one_entry_per_failure_until_blocked_and_one_for_the_block()
    {
        using var factory = new AuthWebApplicationFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        for (var i = 0; i < 25; i++)
        {
            await client.PostAsJsonAsync("/auth/login", new { Key = "" });
        }

        for (var i = 0; i < 25; i++)
        {
            await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "sin-token" }));
        }

        var logins = Entries(factory, "auth.login");
        Assert.Equal(LoginThrottle.MaxFailures + 1, logins.Count);
        Assert.Single(logins, e => e.Message.Contains("bloqueado"));
        Assert.All(logins, e => Assert.Equal(AuditOutcome.Rejected, e.Outcome));
    }

    // Un cliente que solo manda formularios sin token también deja su entrada de bloqueo (una).
    [Fact]
    public async Task A_csrf_only_flood_writes_the_failures_until_blocked_and_one_block_entry()
    {
        using var factory = new AuthWebApplicationFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        for (var i = 0; i < 30; i++)
        {
            await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "sin-token" }));
        }

        var logins = Entries(factory, "auth.login");
        Assert.Equal(LoginThrottle.MaxFailures, logins.Count(e => e.Message.Contains("antiforgery")));
        Assert.Single(logins, e => e.Message.Contains("bloqueado"));
        Assert.Equal(LoginThrottle.MaxFailures + 1, logins.Count);
    }

    // La clave vacía y el formulario sin antiforgery cuentan como fallos: bloquean igual que una clave
    // incorrecta (antes no contaban y se podían repetir sin límite).
    [Fact]
    public async Task Empty_keys_and_csrf_failures_count_towards_the_block()
    {
        using var factory = new AuthWebApplicationFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        for (var i = 0; i < LoginThrottle.MaxFailures / 2; i++)
        {
            await client.PostAsJsonAsync("/auth/login", new { Key = "" });
        }

        for (var i = LoginThrottle.MaxFailures / 2; i < LoginThrottle.MaxFailures; i++)
        {
            await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["key"] = "sin-token" }));
        }

        var blocked = await client.PostAsJsonAsync("/auth/login", new { Key = AuthWebApplicationFactory.UiKey });
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
    }

    [Fact]
    public async Task A_rejected_logout_without_a_session_writes_nothing()
    {
        using var factory = new AuthWebApplicationFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/auth/logout", null)).StatusCode);
        }

        Assert.Empty(Entries(factory, "auth.logout"));
    }

    // /login reparte un token antiforgery válido a cualquiera: con él, un logout anónimo pasa la
    // validación, pero no deja entrada (se podría repetir sin límite). Con sesión, deja exactamente una.
    [Fact]
    public async Task A_successful_logout_is_recorded_only_with_a_valid_session()
    {
        using var factory = new AuthWebApplicationFactory();
        var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        for (var i = 0; i < 5; i++)
        {
            var response = await LogoutAsync(anonymous);
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        }

        Assert.Empty(Entries(factory, "auth.logout"));

        var signedIn = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await signedIn.PostAsJsonAsync("/auth/login", new { Key = AuthWebApplicationFactory.UiKey });
        Assert.Equal(HttpStatusCode.Redirect, (await LogoutAsync(signedIn)).StatusCode);

        var entry = Assert.Single(Entries(factory, "auth.logout"));
        Assert.Equal(AuditOutcome.Ok, entry.Outcome);
    }

    // Con el token antiforgery público de /login, un logout anónimo no puede echar a los demás.
    [Fact]
    public async Task An_anonymous_logout_does_not_sign_out_the_others()
    {
        using var factory = new AuthWebApplicationFactory();
        var signedIn = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        await signedIn.PostAsJsonAsync("/auth/login", new { Key = AuthWebApplicationFactory.UiKey });
        var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        Assert.Equal(HttpStatusCode.Redirect, (await LogoutAsync(anonymous)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await signedIn.GetAsync("/api/pipelines")).StatusCode);
    }

    private static async Task<HttpResponseMessage> LogoutAsync(HttpClient client)
    {
        var html = await (await client.GetAsync("/login")).Content.ReadAsStringAsync();
        var token = System.Text.RegularExpressions.Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
        Assert.NotEmpty(token);
        return await client.PostAsync("/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
    }

    private static List<ActivityLogEntry> Entries(AuthWebApplicationFactory factory, string action) =>
        factory.Services.GetRequiredService<IActivityLog>()
            .Query(new ActivityLogFilter())
            .Where(e => e.Action == action)
            .ToList();
}
