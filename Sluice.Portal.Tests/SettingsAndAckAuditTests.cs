using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// Auditoría de los ajustes y de las aceptaciones de divergencia.
public sealed class SettingsAndAckAuditTests : IDisposable
{
    private const string Webhook = "https://prod.example.com/workflows/x/invoke?sig=firma-secreta";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-settings-audit-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingAuditLog _audit = new();
    private readonly SettingsStore _store;
    private readonly SettingsService _settings;
    private readonly ReconcileAckService _acks;
    private readonly ReportStore _reports;

    public SettingsAndAckAuditTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _store = new SettingsStore(options);
        _settings = new SettingsService(_store, _audit);
        _reports = new ReportStore(options);
        _acks = new ReconcileAckService(_reports, _audit);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Saving_settings_records_the_changed_keys_and_never_the_webhook_url()
    {
        _settings.Save(AuditActor.Ui(), new AppSettings { SchedulerPollMinutes = 10, AlertEnabled = true, AlertWebhookUrl = Webhook });

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("settings.save", AuditOutcome.Ok, null as string), (entry.Action, entry.Outcome, entry.Level));
        Assert.Contains("SchedulerPollMinutes: 5 → 10", entry.Message);
        Assert.Contains("AlertEnabled: false → true", entry.Message);
        Assert.Contains("AlertWebhookUrl: cambiada", entry.Message);
        Assert.DoesNotContain("sig=", entry.Message);
        Assert.DoesNotContain("prod.example.com", entry.Message);
        Assert.DoesNotContain("TaskLeaseSeconds", entry.Message);
        Assert.Equal(10, _store.Get().SchedulerPollMinutes);
    }

    // Desactivar el dry-run activa el borrado de carpetas en el lago del cliente.
    [Fact]
    public void Turning_off_the_snapshot_retention_dry_run_is_a_warning()
    {
        _settings.Save(AuditActor.Ui(), new AppSettings { SourceSnapshotRetentionDryRun = false });

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditOutcome.Ok, "warning"), (entry.Outcome, entry.Level));
        Assert.Contains("SourceSnapshotRetentionDryRun: true → false", entry.Message);
    }

    // U4: activar la retención de origen con el dry-run ya desactivado también empieza a borrar.
    [Fact]
    public void Turning_on_source_retention_with_dry_run_already_off_is_a_warning()
    {
        _store.Save(new AppSettings { SourceSnapshotRetentionDays = 0, SourceSnapshotRetentionDryRun = false });

        _settings.Save(AuditActor.Ui(), new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = false });

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal((AuditOutcome.Ok, "warning"), (entry.Outcome, entry.Level));
        Assert.Contains("SourceSnapshotRetentionDays: 0 → 30", entry.Message);
    }

    // Apagar la simulación sigue siendo un aviso aunque con la retención a 0 aún no borre nada.
    [Fact]
    public void Turning_off_the_dry_run_with_retention_off_is_still_a_warning()
    {
        _store.Save(new AppSettings { SourceSnapshotRetentionDays = 0 });

        _settings.Save(AuditActor.Ui(), new AppSettings { SourceSnapshotRetentionDays = 0, SourceSnapshotRetentionDryRun = false });

        Assert.Equal("warning", Assert.Single(_audit.Entries).Level);
    }

    // Si ya borraba de verdad, cambiar los días no es un aviso.
    [Fact]
    public void Changing_days_while_already_deleting_is_not_a_warning()
    {
        _store.Save(new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = false });

        _settings.Save(AuditActor.Ui(), new AppSettings { SourceSnapshotRetentionDays = 60, SourceSnapshotRetentionDryRun = false });

        Assert.Null(Assert.Single(_audit.Entries).Level);
    }

    [Fact]
    public void Saving_without_changes_says_so()
    {
        _settings.Save(AuditActor.Ui(), new AppSettings());

        Assert.Equal("Ajustes guardados sin cambios.", Assert.Single(_audit.Entries).Message);
    }

    [Fact]
    public void Invalid_settings_are_recorded_as_rejected_and_not_saved()
    {
        Assert.Throws<InvalidOperationException>(() => _settings.Save(AuditActor.Ui(), new AppSettings { SchedulerPollMinutes = 0 }));

        Assert.Equal(AuditOutcome.Rejected, Assert.Single(_audit.Entries).Outcome);
        Assert.Equal(5, _store.Get().SchedulerPollMinutes);
    }

    [Fact]
    public void Accepting_and_removing_a_divergence_records_one_entry_each()
    {
        _acks.Accept(AuditActor.Ui(), "pipe-1", "custtable", 2.5);
        Assert.True(_reports.GetAcks("pipe-1").ContainsKey("custtable"));
        _acks.Remove(AuditActor.Ui(), "pipe-1", "custtable");
        Assert.False(_reports.GetAcks("pipe-1").ContainsKey("custtable"));

        Assert.Equal(
            [("reconcile.accept", "custtable"), ("reconcile.unaccept", "custtable")],
            _audit.Entries.Select(e => (e.Action, e.Target)));
        Assert.Contains("2.50%", _audit.Entries[0].Message);
        Assert.All(_audit.Entries, e => Assert.Equal(("pipe-1", AuditOutcome.Ok), (e.PipelineId, e.Outcome)));
    }
}
