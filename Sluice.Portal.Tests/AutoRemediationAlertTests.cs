using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// F10: el aviso de conciliación de un job que podía corregirse solo sale al cerrarlo, después de
// intentar la corrección, y dice lo que pasó: scheduled (lanzada), failed (no se pudo) u off.
public sealed partial class AutoRemediationTests
{
    private readonly RecordingWebhookHandler _webhook = new();

    [Fact]
    public async Task Aviso_aplazado_dice_scheduled_cuando_la_correccion_se_lanza()
    {
        _settings.Save(new AppSettings { AutoRemediate = true });
        CreateFinishingJobWithPendingAlert("job-ok", "account");

        await RouterWithAlerts().RouteCompletedTaskAsync(ReconcileTask("job-ok"));

        Assert.Single(_jobs.List(pipelineId: PipelineId), j => j.Type == JobType.ResyncTable);
        Assert.Equal("scheduled", AutoRemediationSent());
    }

    [Fact]
    public async Task Aviso_aplazado_dice_failed_y_el_motivo_si_no_se_puede_lanzar()
    {
        _settings.Save(new AppSettings { AutoRemediate = true });
        CreateFinishingJobWithPendingAlert("job-busy-alert", "account");
        _jobs.Create(new Job { Id = "job-other", PipelineId = PipelineId, Status = JobStatus.Running });

        await RouterWithAlerts().RouteCompletedTaskAsync(ReconcileTask("job-busy-alert"));

        Assert.Equal("failed", AutoRemediationSent());
        using var doc = JsonDocument.Parse(Assert.Single(_webhook.Bodies));
        Assert.Contains("could not be launched", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Aviso_aplazado_dice_off_con_la_correccion_desactivada()
    {
        CreateFinishingJobWithPendingAlert("job-off-alert", "account");

        await RouterWithAlerts().RouteCompletedTaskAsync(ReconcileTask("job-off-alert"));

        Assert.Equal("off", AutoRemediationSent());
    }

    [Fact]
    public async Task Sin_aviso_aplazado_no_manda_nada()
    {
        _settings.Save(new AppSettings { AutoRemediate = true });
        CreateFinishingJob("job-no-alert", JobType.Incremental, "account");

        await RouterWithAlerts().RouteCompletedTaskAsync(ReconcileTask("job-no-alert"));

        Assert.Empty(_webhook.Bodies);
    }

    private StageRouter RouterWithAlerts()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = "https://hooks.example/run" });
        var alerts = new AlertService(options, _settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook));
        return new StageRouter(_tasks, _jobs, _orchestration, _settings, alerts);
    }

    private void CreateFinishingJobWithPendingAlert(string id, string actionable)
    {
        CreateFinishingJob(id, JobType.Incremental, actionable);
        var alert = new ReconcileAlert
        {
            EventType = ReconcileAlert.Divergence,
            PipelineId = PipelineId,
            JobId = id,
            Message = "Reconcile divergence exceeded threshold.",
            Entities = actionable.Split(','),
            AutoFixEligible = true,
        };
        var job = _jobs.Get(id)!;
        _jobs.Update(id, job with
        {
            Summary = new Dictionary<string, object?>(job.Summary)
            {
                [AutoRemediation.PendingAlertKey] = JsonSerializer.Serialize(alert, JsonDefaults.Options),
            },
        });
    }

    private string? AutoRemediationSent()
    {
        using var doc = JsonDocument.Parse(Assert.Single(_webhook.Bodies));
        return doc.RootElement.GetProperty("autoRemediation").GetString();
    }
}
