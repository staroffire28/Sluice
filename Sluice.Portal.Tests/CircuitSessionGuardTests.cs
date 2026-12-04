using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Auth;

namespace Sluice.Portal.Tests;

// Un circuito abierto seguía operando el portal tras cerrar sesión en otra pestaña o caducar la
// cookie: la sesión solo se comprobaba al abrir el websocket de /_blazor.
public class CircuitSessionGuardTests : IDisposable
{
    private readonly string _dataDir;
    private readonly FixedTimeProvider _time = new();
    private readonly RecordingNavigationManager _navigation = new();
    private int _processed;

    public CircuitSessionGuardTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-circuit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Valid_session_lets_activity_through()
    {
        var tokens = CreateTokens();
        var activity = CreateActivity(Options(), tokens, tokens.CreateToken());

        await activity();
        await activity();

        Assert.Equal(2, _processed);
        Assert.Empty(_navigation.Navigations);
    }

    [Fact]
    public async Task Logout_elsewhere_blocks_activity_and_sends_to_login_once()
    {
        var tokens = CreateTokens();
        var activity = CreateActivity(Options(), tokens, tokens.CreateToken());
        await activity();

        tokens.RevokeAll();
        await activity();
        await activity();

        Assert.Equal(1, _processed);
        Assert.Equal([("/login", true)], _navigation.Navigations);
    }

    [Fact]
    public async Task Expired_session_blocks_activity_and_sends_to_login()
    {
        var tokens = CreateTokens(sessionHours: 1);
        var activity = CreateActivity(Options(sessionHours: 1), tokens, tokens.CreateToken());

        _time.Advance(TimeSpan.FromHours(2));
        await activity();

        Assert.Equal(0, _processed);
        Assert.Equal([("/login", true)], _navigation.Navigations);
    }

    // Capturado sin token no es "aún sin capturar": se bloquea.
    [Fact]
    public async Task Captured_without_a_token_blocks_activity()
    {
        var activity = CreateActivity(Options(), CreateTokens(), token: null);

        await activity();

        Assert.Equal(0, _processed);
        Assert.Equal([("/login", true)], _navigation.Navigations);
    }

    // La primera actividad del circuito (montar Routes) llega antes de que Routes entregue el token.
    [Fact]
    public async Task Activity_before_the_token_is_captured_goes_through()
    {
        var tokens = CreateTokens();
        var guard = new CircuitSessionGuard(Options(), tokens, _navigation);
        var handler = guard.CreateInboundActivityHandler(_ => { _processed++; return Task.CompletedTask; });

        await handler(null!);

        Assert.Equal(1, _processed);
        Assert.Empty(_navigation.Navigations);
    }

    [Theory]
    [InlineData("none", "ui-key")]
    [InlineData("key", null)]
    public async Task Without_ui_auth_activity_always_goes_through(string authMode, string? uiKey)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new AppOptions
        {
            DataDir = _dataDir,
            AuthMode = authMode,
            UiApiKey = uiKey,
        });
        var activity = CreateActivity(options, new SessionTokenService(options, _time), token: null);

        await activity();

        Assert.Equal(1, _processed);
        Assert.Empty(_navigation.Navigations);
    }

    private Func<Task> CreateActivity(IOptions<AppOptions> options, SessionTokenService tokens, string? token)
    {
        var guard = new CircuitSessionGuard(options, tokens, _navigation);
        guard.Capture(token);
        // El contexto de la actividad no se puede construir fuera de Blazor y el guard no lo usa.
        var handler = guard.CreateInboundActivityHandler(_ => { _processed++; return Task.CompletedTask; });
        return () => handler(null!);
    }

    private IOptions<AppOptions> Options(int sessionHours = 12) =>
        Microsoft.Extensions.Options.Options.Create(new AppOptions
        {
            DataDir = _dataDir,
            UiApiKey = "circuit-test-key",
            SessionExpiryHours = sessionHours,
        });

    private SessionTokenService CreateTokens(int sessionHours = 12) => new(Options(sessionHours), _time);

    private sealed class RecordingNavigationManager : NavigationManager
    {
        public RecordingNavigationManager() => Initialize("http://localhost/", "http://localhost/pipelines");

        public List<(string Uri, bool ForceLoad)> Navigations { get; } = [];

        protected override void NavigateToCore(string uri, NavigationOptions options) =>
            Navigations.Add((uri, options.ForceLoad));
    }
}
