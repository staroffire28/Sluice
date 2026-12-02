using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Un Run manual que se para en un snapshot cerrado pero incompleto cerraba Ok y nadie se enteraba (el
// scheduler retiene y alerta, pero no lanza ese job). Ahora avisa por el webhook, una sola vez por
// snapshot (y de nuevo a las 24 h), con la misma marca que usa el scheduler.
public sealed class IngestExecutorIncompleteSnapshotAlertTests : IDisposable
{
    private const string PipelineId = "pipe-incomplete";
    private const string S1 = "2026-06-08T10.00.00Z";
    private const string Current = "2026-06-08T11.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-incomplete-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly RecordingWebhookHandler _webhook = new();
    private int _jobCount;

    public IngestExecutorIncompleteSnapshotAlertTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = "https://hooks.example/sluice" });
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _jobs = new JobService(new JobStore(_options));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_run_stopped_at_an_incomplete_snapshot_alerts_once()
    {
        await RunAsync();
        await RunAsync();

        var body = Assert.Single(_webhook.Bodies);
        Assert.Contains("snapshot.incomplete", body);
        Assert.Contains(S1, body);
        Assert.NotNull(new PipelineStateStore(_options).GetOrCreate(PipelineId).IncompleteSnapshot!.LastAlertedAt);
    }

    // F2 (paso 2): con el webhook caído no va a la cola de reenvío. No cuenta como avisado, así que el
    // siguiente Run (o el scheduler) lo repite; encolarlo añadiría una copia por intento.
    [Fact]
    public async Task An_undelivered_incomplete_snapshot_alert_is_not_queued_for_resend()
    {
        _webhook.StatusCode = System.Net.HttpStatusCode.InternalServerError;

        await RunAsync();

        Assert.Contains(_webhook.Bodies, b => b.Contains("snapshot.incomplete"));
        Assert.Null(new PipelineStateStore(_options).GetOrCreate(PipelineId).IncompleteSnapshot!.LastAlertedAt);
        var outbox = Path.Combine(_dataDir, "alerts", "outbox");
        Assert.False(Directory.Exists(outbox) && Directory.EnumerateFiles(outbox).Any());
    }

    // El scheduler ya avisó de este snapshot hace poco: el Run manual no repite la alerta.
    [Fact]
    public async Task A_snapshot_the_scheduler_already_alerted_is_not_alerted_again()
    {
        var states = new PipelineStateStore(_options);
        states.Save(states.GetOrCreate(PipelineId) with
        {
            IncompleteSnapshot = new IncompleteSnapshot { Name = S1, FirstSeenAt = DateTimeOffset.UtcNow.AddHours(-2), LastAlertedAt = DateTimeOffset.UtcNow.AddHours(-1) },
        });

        await RunAsync();

        Assert.Empty(_webhook.Bodies);
    }

    // Un run que lanzó el scheduler espera la misma gracia que él: el snapshot puede estar aún
    // escribiéndose.
    [Fact]
    public async Task A_scheduler_run_within_the_grace_does_not_alert_yet()
    {
        await RunAsync(Sluice.Portal.Services.Logging.AuditActor.Scheduler);

        Assert.Empty(_webhook.Bodies);
        Assert.Null(new PipelineStateStore(_options).GetOrCreate(PipelineId).IncompleteSnapshot!.LastAlertedAt);
    }

    private async Task RunAsync(Sluice.Portal.Services.Logging.AuditActor? triggeredBy = null)
    {
        var jobId = $"job-{++_jobCount}";
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = PipelineId,
            TriggeredBy = triggeredBy,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var settings = new SettingsStore(_options);
        var executor = new IngestExecutor(
            _jobs,
            TestPipelines.Create(_options, new PipelineStore(_options), connections),
            new PipelineStateStore(_options),
            new TablePauseStore(_options),
            new FakeAdlsFactory(new IncompleteLake(), new LocalParquetStore(Path.Combine(_dataDir, "parquet"))),
            new IngestManifestStore(_options),
            _options,
            NullLogger<IngestExecutor>.Instance,
            alerts: new AlertService(_options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook)),
            settings: settings);

        await executor.ExecuteAsync(new PipelineTask { Id = $"task-{jobId}", JobId = jobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        Assert.Equal(JobStatus.Running, _jobs.Get(jobId)!.Status);
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // S1 está cerrado (la carpeta en escritura es la siguiente) pero su volcado no terminó.
    private sealed class IncompleteLake : IAdlsClient
    {
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([S1, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(false, "acct", $"Snapshot '{snapshot}' has no non-empty CSV in any entity."));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
