using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// Dead-man: el monitor externo solo sirve si un ping fallido cuenta como fallo y no cuelga el poll.
public sealed class DeadmanServiceTests
{
    private const string PingUrl = "https://ping.example/hb/TOKEN123";

    private readonly StubHandler _handler = new();
    private readonly CapturingLogger _logger = new();

    private DeadmanService CreateService(string? url = PingUrl) =>
        new(Options.Create(new AppOptions { DeadmanPingUrl = url }), new StubFactory(_handler), _logger);

    [Fact]
    public async Task Ping_correcto_queda_como_ultimo_ping()
    {
        var service = CreateService();

        await service.PingAsync();

        Assert.Equal(1, _handler.Requests);
        Assert.True(service.LastPing!.Success);
        Assert.Equal("HTTP 200", service.LastPing.Detail);
    }

    // Antes el código HTTP se ignoraba: un 5xx del monitor pasaba por ping correcto.
    [Fact]
    public async Task Respuesta_de_error_cuenta_como_fallo()
    {
        _handler.Respond = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var service = CreateService();

        await service.PingAsync();

        Assert.False(service.LastPing!.Success);
        Assert.Equal("HTTP 503", service.LastPing.Detail);
    }

    [Fact]
    public async Task Timeout_cuenta_como_fallo()
    {
        _handler.Respond = () => throw new TaskCanceledException("timeout");
        var service = CreateService();

        await service.PingAsync();

        Assert.False(service.LastPing!.Success);
        Assert.StartsWith("Timeout", service.LastPing.Detail);
    }

    // La URL lleva el token del monitor: en el log solo el host.
    [Fact]
    public async Task Error_de_red_cuenta_como_fallo_y_el_log_solo_lleva_el_host()
    {
        _handler.Respond = () => throw new HttpRequestException($"No such host is known. ({PingUrl})");
        var service = CreateService();

        await service.PingAsync();

        Assert.False(service.LastPing!.Success);
        Assert.Equal("Network error", service.LastPing.Detail);
        Assert.Contains(_logger.Messages, m => m.Contains("ping.example"));
        Assert.DoesNotContain(_logger.Messages, m => m.Contains("TOKEN123"));
    }

    [Fact]
    public async Task Sin_URL_no_hace_ping()
    {
        var service = CreateService(url: null);

        await service.PingAsync();

        Assert.False(service.IsConfigured);
        Assert.Equal(0, _handler.Requests);
        Assert.Null(service.LastPing);
    }

    // Un apagado no dice nada del monitor.
    [Fact]
    public async Task Cancelado_por_quien_llama_no_registra_resultado()
    {
        using var cts = new CancellationTokenSource();
        _handler.Respond = () =>
        {
            cts.Cancel();
            throw new TaskCanceledException();
        };
        var service = CreateService();

        await service.PingAsync(cts.Token);

        Assert.Null(service.LastPing);
    }

    // El ping pasa por IHttpClientFactory, cuyo log por defecto escribe la URL completa (con el token)
    // en cada petición. Con la app real (DI y logging reales) el token no debe salir en ningún log.
    [Fact]
    public async Task El_token_de_la_URL_no_sale_en_ningun_log_de_la_app()
    {
        await using var factory = new DeadmanLogFactory();
        var service = factory.Services.GetRequiredService<DeadmanService>();

        await service.PingAsync();

        Assert.True(service.LastPing!.Success);
        Assert.DoesNotContain(factory.Logs.Messages, m => m.Contains("TOKEN123"));
    }

    private sealed class DeadmanLogFactory : ApiWebApplicationFactory
    {
        public CapturingLoggerProvider Logs { get; } = new();

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings) { ["DEADMAN_PING_URL"] = PingUrl };

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<ILoggerProvider>(Logs);
            services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => new StubHandler()));
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public Func<HttpResponseMessage> Respond { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(Respond());
        }
    }

    private sealed class StubFactory(StubHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CapturingLogger : ILogger<DeadmanService>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + (exception is null ? "" : " " + exception));
    }
}
