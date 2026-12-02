using System.Net;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests.Fakes;

// Dobles compartidos por los tests de los servicios en segundo plano (scheduler, retención, worker host).

// Log de actividad en memoria; ThrowOnAction permite forzar un fallo en una acción concreta.
internal sealed class RecordingActivityLog : IActivityLog
{
    private readonly object _lock = new();
    private readonly List<(string Action, string Message, string Level)> _entries = [];

    public string? ThrowOnAction { get; init; }

    public IReadOnlyList<(string Action, string Message, string Level)> Entries
    {
        get { lock (_lock) { return [.. _entries]; } }
    }

    public void LogSystem(string action, string message, string? pipelineId = null, string? jobId = null, string level = "info")
    {
        if (action == ThrowOnAction)
        {
            throw new IOException($"activity log forzado a fallar en '{action}'");
        }

        lock (_lock)
        {
            _entries.Add((action, message, level));
        }
    }

    public ActivityLogPage QueryPage(ActivityLogFilter filter, int page, int pageSize) =>
        new([], 0, page);

    public IReadOnlyList<ActivityLogEntry> Query(ActivityLogFilter filter) => [];
}

// Auditoría en memoria: lo que los servicios registran con IAuditLog.Record.
internal sealed class RecordingAuditLog : IAuditLog
{
    private readonly object _lock = new();
    private readonly List<AuditEntry> _entries = [];

    public IReadOnlyList<AuditEntry> Entries
    {
        get { lock (_lock) { return [.. _entries]; } }
    }

    public void Record(AuditActor actor, string action, AuditOutcome outcome, string? pipelineId, string? jobId, string? target, string message, string? level = null)
    {
        lock (_lock)
        {
            _entries.Add(new AuditEntry(actor, action, outcome, pipelineId, jobId, target, message, level));
        }
    }
}

internal sealed record AuditEntry(AuditActor Actor, string Action, AuditOutcome Outcome, string? PipelineId, string? JobId, string? Target, string Message, string? Level = null);

// Webhook falso: guarda los cuerpos recibidos y permite esperar a que lleguen N peticiones.
internal sealed class RecordingWebhookHandler : HttpMessageHandler
{
    private readonly object _lock = new();
    private readonly List<string> _bodies = [];

    // Lo que responde el webhook; con un 4xx la alerta no se entrega (y no se reintenta).
    public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

    // Se ejecuta mientras la petición está en vuelo, antes de responder.
    public Action? OnSend { get; set; }

    public IReadOnlyList<string> Bodies
    {
        get { lock (_lock) { return [.. _bodies]; } }
    }

    public async Task WaitForRequestsAsync(int expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Bodies.Count < expected)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Solo llegaron {Bodies.Count} de {expected} peticiones al webhook.");
            await Task.Delay(10);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(CancellationToken.None);
        lock (_lock)
        {
            _bodies.Add(body);
        }

        OnSend?.Invoke();
        return new HttpResponseMessage(StatusCode);
    }
}

internal sealed class RecordingHttpClientFactory(RecordingWebhookHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

