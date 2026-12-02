using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// R1 y F2: el último reporte de un pipeline sale de un puntero latest-{pipeline}.json que se escribe
// al guardar, en vez de deserializar todos los reportes de todos los pipelines en cada llamada. Un
// reporte ilegible se omite con un aviso en el log, y el re-sync no deja un job huérfano por él.
public sealed class ReportLatestPointerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 20, 10, 0, 0, TimeSpan.Zero);

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-report-latest-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingLogger _logger = new();
    private readonly ReportStore _reports;

    public ReportLatestPointerTests()
    {
        // Como DataDirectoryInitializer al arrancar.
        Directory.CreateDirectory(Path.Combine(_dataDir, "reports", "reconcile"));
        Directory.CreateDirectory(Path.Combine(_dataDir, "reports", "diff"));
        _reports = new ReportStore(Options.Create(new AppOptions { DataDir = _dataDir }), _logger);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Saving_a_report_leaves_a_pointer_that_the_latest_lookup_follows()
    {
        _reports.SaveReconcile(Reconcile("recon-job-a1", "pipe-a", T0));
        _reports.SaveReconcile(Reconcile("recon-job-a2", "pipe-a", T0.AddHours(1)));
        _reports.SaveReconcile(Reconcile("recon-job-b1", "pipe-b", T0.AddHours(2)));

        Assert.True(File.Exists(Path.Combine(_dataDir, "reports", "reconcile", "latest-pipe-a.json")));
        // Un reporte escrito sin pasar por Save (p. ej. por una réplica antigua) no se ve: la
        // consulta no recorre la carpeta mientras el puntero sea válido.
        WriteRaw("reconcile", "recon-job-a3", Reconcile("recon-job-a3", "pipe-a", T0.AddHours(3)));

        Assert.Equal("recon-job-a2", _reports.GetLatestReconcile("pipe-a")!.Id);
        Assert.Equal("recon-job-b1", _reports.GetLatestReconcile("pipe-b")!.Id);
    }

    // Un reporte más antiguo guardado después no mueve el puntero hacia atrás.
    [Fact]
    public void An_older_report_saved_later_does_not_move_the_pointer_back()
    {
        _reports.SaveReconcile(Reconcile("recon-job-new", "pipe-a", T0.AddHours(1)));
        _reports.SaveReconcile(Reconcile("recon-job-old", "pipe-a", T0));

        Assert.Equal("recon-job-new", _reports.GetLatestReconcile("pipe-a")!.Id);
    }

    // Reportes de antes del puntero: se buscan una vez entre todos y el puntero queda escrito.
    [Fact]
    public void Without_a_pointer_the_latest_is_found_and_the_pointer_is_written()
    {
        WriteRaw("reconcile", "recon-job-a1", Reconcile("recon-job-a1", "pipe-a", T0));
        WriteRaw("reconcile", "recon-job-a2", Reconcile("recon-job-a2", "pipe-a", T0.AddHours(1)));
        WriteRaw("reconcile", "recon-job-b1", Reconcile("recon-job-b1", "pipe-b", T0.AddHours(2)));

        Assert.Equal("recon-job-a2", _reports.GetLatestReconcile("pipe-a")!.Id);
        Assert.True(File.Exists(Path.Combine(_dataDir, "reports", "reconcile", "latest-pipe-a.json")));
        Assert.Null(_reports.GetLatestReconcile("pipe-c"));
    }

    // El reporte apuntado desaparece (retención o borrado a mano): la búsqueda encuentra el anterior y
    // el puntero pasa a él aunque sea más antiguo, en vez de quedarse muerto para siempre.
    [Fact]
    public void A_pointer_to_a_missing_report_is_replaced_by_the_scan()
    {
        _reports.SaveReconcile(Reconcile("recon-job-a1", "pipe-a", T0));
        _reports.SaveReconcile(Reconcile("recon-job-a2", "pipe-a", T0.AddHours(1)));
        File.Delete(Path.Combine(_dataDir, "reports", "reconcile", "recon-job-a2.json"));

        Assert.Equal("recon-job-a1", _reports.GetLatestReconcile("pipe-a")!.Id);
        Assert.Contains("recon-job-a1", File.ReadAllText(Path.Combine(_dataDir, "reports", "reconcile", "latest-pipe-a.json")));
    }

    [Fact]
    public void An_unreadable_report_is_skipped_with_a_warning()
    {
        WriteRaw("reconcile", "recon-job-a1", Reconcile("recon-job-a1", "pipe-a", T0));
        File.WriteAllText(Path.Combine(_dataDir, "reports", "reconcile", "recon-job-broken.json"), "{ esto no es json");

        Assert.Equal("recon-job-a1", _reports.GetLatestReconcile("pipe-a")!.Id);
        var warning = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("recon-job-broken.json", warning.Message);
    }

    [Fact]
    public void Diff_and_value_reports_follow_their_own_pointer()
    {
        _reports.SaveDiff(new DiffReport { Id = "diff-job-1", PipelineId = "pipe-a", JobId = "job-1", CreatedAt = T0.AddHours(1) });
        _reports.SaveDiff(new DiffReport { Id = "diff-job-0", PipelineId = "pipe-a", JobId = "job-0", CreatedAt = T0 });
        _reports.SaveValues(new ValueCompareReport { Id = "values-job-1", PipelineId = "pipe-a", JobId = "job-1", CreatedAt = T0 });
        File.WriteAllText(Path.Combine(_dataDir, "reports", "values", "values-job-broken.json"), "{");

        Assert.Equal("diff-job-1", _reports.GetLatestDiff("pipe-a")!.Id);
        Assert.Equal("values-job-1", _reports.GetLatestValues("pipe-a")!.Id);
        Assert.True(File.Exists(Path.Combine(_dataDir, "reports", "diff", "latest-pipe-a.json")));
        Assert.True(File.Exists(Path.Combine(_dataDir, "reports", "values", "latest-pipe-a.json")));
    }

    // F2: con un reporte ilegible, el re-sync creaba el job y luego fallaba al leer los reportes: el
    // job quedaba en Running hasta que el vigilante lo cerraba.
    [Fact]
    public async Task A_resync_with_an_unreadable_report_starts_and_leaves_no_orphan_job()
    {
        Directory.CreateDirectory(Path.Combine(_dataDir, "reports", "reconcile"));
        File.WriteAllText(Path.Combine(_dataDir, "reports", "reconcile", "recon-job-broken.json"), "{");
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var jobs = new JobService(new JobStore(options));
        var orchestration = new OrchestrationService(
            options, new SinglePipelineService("pipe-a"), jobs, new TaskStore(options, new SettingsStore(options)),
            new WorkerRegistry(options), new IngestManifestStore(options), _reports, new NoArtifacts(), new RecordingAuditLog());

        var job = await orchestration.ResyncTableAsync(AuditActor.Ui(), "pipe-a", "custtable", ResyncMode.Reload);

        Assert.Equal(job.Id, Assert.Single(jobs.ListRunning()).Id);
    }

    private static ReconcileReport Reconcile(string id, string pipelineId, DateTimeOffset createdAt) =>
        new() { Id = id, PipelineId = pipelineId, JobId = id["recon-".Length..], CreatedAt = createdAt };

    private void WriteRaw<T>(string kind, string id, T report)
    {
        var dir = Path.Combine(_dataDir, "reports", kind);
        Directory.CreateDirectory(dir);
        AtomicJsonFile.Write(Path.Combine(dir, $"{id}.json"), report);
    }

    private sealed class RecordingLogger : ILogger<ReportStore>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class NoArtifacts : IParquetArtifactService
    {
        public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pipelineId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Stream?> OpenAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(AuditActor actor, string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<bool> DeleteUnauditedAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SinglePipelineService(string id) : IPipelineService
    {
        public IReadOnlyList<PipelineModel> List() => throw new NotSupportedException();

        public PipelineModel? Get(string pipelineId) => pipelineId == id
            ? new PipelineModel { Id = id, Name = id, SourceId = "src-1", DestinationId = "dst-1" }
            : null;

        public PipelineModel Create(AuditActor actor, PipelineModel pipeline) => throw new NotSupportedException();
        public Task<PipelineModel?> UpdateAsync(AuditActor actor, string pipelineId, PipelineModel pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineModel? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string pipelineId, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }
}
