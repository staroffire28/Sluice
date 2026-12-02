using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// A1: una acción que quien la pidió cancela queda en el registro como Cancelled (antes no dejaba
// entrada). Cancelled se decide con el token del llamador, no con el de la excepción: un timeout
// interno (interop de JS, Azure SDK) también lanza TaskCanceledException con su propio token
// cancelado, y eso es un fallo, no una cancelación.
public sealed class AuditCancellationTests : IClassFixture<ApiWebApplicationFactory>, IDisposable
{
    private const string PipelineId = "pipe-audit-cancel";

    private readonly ApiWebApplicationFactory _factory;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-audit-cancel-" + Guid.NewGuid().ToString("N"));
    private readonly ActivityLogStore _log;

    public AuditCancellationTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        Directory.CreateDirectory(_dataDir);
        _log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_cancellation_by_the_caller_is_recorded_as_cancelled_with_a_warning()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _log.AuditAsync<int>(
            AuditActor.Ui(), "pipeline.reset", PipelineId,
            () => throw new OperationCanceledException(cts.Token),
            _ => new AuditResult("hecho"),
            $"No se pudo resetear {PipelineId}",
            failureKey: "Activity.Failed.Reset", failureArgs: [PipelineId],
            cancellationToken: cts.Token));

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal((AuditOutcome.Cancelled, "warning", "pipeline.reset"), (entry.Outcome, entry.Level, entry.Action));
        Assert.Equal("Activity.Cancelled", entry.MessageKey);
        Assert.Equal($"No se pudo resetear {PipelineId}: se canceló antes de terminar.", entry.Message);
    }

    // Un timeout interno lanza TaskCanceledException con su propio token cancelado, pero el llamador
    // no canceló: es un fallo con su mensaje, no una cancelación.
    [Fact]
    public async Task A_cancellation_the_caller_did_not_ask_for_is_recorded_as_an_error_with_its_message()
    {
        using var caller = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource();
        timeout.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _log.AuditAsync<int>(
            AuditActor.Ui(), "job.report", PipelineId,
            () => throw new TaskCanceledException("Interop timed out.", null, timeout.Token),
            _ => new AuditResult("hecho"),
            "No se pudo generar el reporte",
            cancellationToken: caller.Token));

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal((AuditOutcome.Error, "error"), (entry.Outcome, entry.Level));
        Assert.Equal("No se pudo generar el reporte: Interop timed out.", entry.Message);
    }

    // Sin token del llamador nadie puede haber cancelado: una OperationCanceledException es un fallo.
    [Fact]
    public async Task An_action_without_a_caller_token_is_never_recorded_as_cancelled()
    {
        using var inner = new CancellationTokenSource();
        inner.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _log.AuditAsync<int>(
            AuditActor.Ui(), "job.report", PipelineId,
            () => throw new OperationCanceledException(inner.Token),
            _ => new AuditResult("hecho"),
            "No se pudo generar el reporte"));

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal(AuditOutcome.Error, entry.Outcome);
        Assert.StartsWith("No se pudo generar el reporte: ", entry.Message);
    }

    // La variante síncrona sigue el mismo criterio.
    [Fact]
    public void The_synchronous_variant_records_a_cancellation_by_the_caller_as_cancelled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => _log.Audit<int>(
            AuditActor.Ui(), "settings.save", null,
            () => throw new OperationCanceledException(cts.Token),
            _ => new AuditResult("hecho"),
            "No se pudieron guardar los ajustes",
            cancellationToken: cts.Token));

        Assert.Equal(AuditOutcome.Cancelled, Assert.Single(_log.Query(new ActivityLogFilter())).Outcome);
    }

    // La página de Logs filtra por nivel (warning) y el CSV escribe el resultado en minúsculas.
    [Fact]
    public async Task A_cancelled_entry_is_found_by_the_warning_filter_and_exported_as_cancelled()
    {
        var audit = _factory.Services.GetRequiredService<IAuditLog>();
        audit.Record(AuditActor.Ui(), "pipeline.cancel-export-check", AuditOutcome.Cancelled, PipelineId, null, null,
            "No se pudo resetear: se canceló antes de terminar.");

        var log = _factory.Services.GetRequiredService<IActivityLog>();
        Assert.Contains(log.Query(new ActivityLogFilter(Level: "warning")), e => e.Action == "pipeline.cancel-export-check");
        var export = await _factory.CreateAuthenticatedClient().GetAsync("/api/logs/export?search=pipeline.cancel-export-check");
        var csv = (await export.Content.ReadAsStringAsync()).TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains(csv.Skip(1), line => line.Contains("pipeline.cancel-export-check") && line.Contains(",cancelled,"));
    }
}
