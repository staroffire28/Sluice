using System.Globalization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F5: la purga de snapshots deja constancia de qué carpetas borró (rango en el registro de
// actividad, cada una en el log de la aplicación), y un apagado durante el barrido no se anota
// como fallo ni alerta, pero lo ya borrado sí queda anotado.
public sealed class SnapshotRetentionAuditTrailTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int K = SnapshotRetentionService.KeepLastProcessedSnapshots;
    private const string Settled = "2026-06-24T08.00.00Z";

    // Procesados 24, piso 14: los 10 más viejos (1 a 10 de mayo) superan los 7 días.
    private static readonly List<string> Snapshots = Enumerable.Range(1, K + 10)
        .Select(i => $"2026-05-{i:D2}T08.00.00Z")
        .Append(Settled)
        .ToList();

    private static readonly string Newest = Snapshots[^2];

    private static readonly IStringLocalizer L = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance)
        .Create(typeof(SharedResource));

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-snapshot-audit-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private static string Day(int day) => $"2026-05-{day:D2}T08.00.00Z";

    // --- (a) constancia de qué se borró ---

    [Fact]
    public async Task Barrido_LaEntradaDelPipelineNombraLaPrimeraYLaUltimaBorradas()
    {
        var lake = new LakeClient();
        var activity = new RecordingActivityLog();

        var result = await Sweep(new LakeFactory(("src-1", lake)), activity, rows: [("pipe-a", "src-1", Newest)]);

        Assert.Equal(10, result.Deleted);
        Assert.Equal(Snapshots.Take(10), lake.DeletedFolders);
        var entry = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.sweep" && e.Message.StartsWith("Pipeline pipe-a:"));
        Assert.Equal(
            $"Pipeline pipe-a: 10 snapshot(s) origen eliminados, de {lake.DeletedFolders[0]} a {lake.DeletedFolders[^1]} (antigüedad 7d, piso {K}).",
            entry.Message);
        Assert.Equal("info", entry.Level);
    }

    [Fact]
    public async Task Barrido_UnaSolaCarpeta_SeNombraSinRango()
    {
        var lake = new LakeClient();
        var activity = new RecordingActivityLog();

        // Procesados 15 (hasta el 15 de mayo), piso 14: solo sobra la del 1 de mayo.
        var result = await Sweep(new LakeFactory(("src-1", lake)), activity, rows: [("pipe-a", "src-1", Day(15))]);

        Assert.Equal(1, result.Deleted);
        Assert.Equal([Day(1)], lake.DeletedFolders);
        var entry = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.sweep" && e.Message.StartsWith("Pipeline pipe-a:"));
        Assert.Equal($"Pipeline pipe-a: 1 snapshot origen eliminado, {Day(1)} (antigüedad 7d, piso {K}).", entry.Message);
    }

    // El rango y el recuento son de las borradas, no de las elegibles: si falla la primera o la
    // última elegible, el rango empieza o acaba en la siguiente que sí se borró.
    [Theory]
    [InlineData(5, 1, 10)]
    [InlineData(1, 2, 10)]
    [InlineData(10, 1, 9)]
    public async Task Barrido_UnaCarpetaQueFalla_TieneSuAvisoYNoEntraEnElRango(int failing, int first, int last)
    {
        var lake = new LakeClient { FailOn = { [Day(failing)] = () => new IOException("lago no disponible") } };
        var activity = new RecordingActivityLog();

        var result = await Sweep(new LakeFactory(("src-1", lake)), activity, rows: [("pipe-a", "src-1", Newest)]);

        Assert.Equal(9, result.Deleted);
        Assert.DoesNotContain(Day(failing), lake.DeletedFolders);
        var failure = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.error");
        Assert.Equal($"Pipeline pipe-a: no se pudo borrar snapshot {Day(failing)}: lago no disponible", failure.Message);
        Assert.Equal("warning", failure.Level);
        var entry = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.sweep" && e.Message.StartsWith("Pipeline pipe-a:"));
        Assert.Equal(
            $"Pipeline pipe-a: 9 snapshot(s) origen eliminados, de {Day(first)} a {Day(last)} (antigüedad 7d, piso {K}).",
            entry.Message);
    }

    [Fact]
    public async Task Barrido_CadaCarpetaBorradaSaleEnElLogDeLaAplicacion()
    {
        var lake = new LakeClient { FailOn = { [Day(5)] = () => new IOException("lago no disponible") } };
        var provider = new CapturingLoggerProvider();
        using var loggerFactory = LoggerFactory.Create(b => b.AddProvider(provider));

        await Sweep(new LakeFactory(("src-1", lake)), new RecordingActivityLog(), loggerFactory.CreateLogger<SnapshotRetentionService>(),
            rows: [("pipe-a", "src-1", Newest)]);

        var logged = provider.Messages.ToList();
        foreach (var folder in lake.DeletedFolders)
        {
            Assert.Single(logged, m => m.Contains(folder) && m.Contains("pipe-a") && !m.Contains("no se pudo"));
        }

        Assert.DoesNotContain(logged, m => m.Contains(Day(5)) && !m.Contains("no se pudo"));
    }

    // Las entradas se guardan con clave y argumentos: se pintan en el idioma de quien las ve. Una
    // entrada antigua (clave Sweep, sin rango) se sigue pintando igual.
    [Fact]
    public async Task Barrido_LasEntradasSePintanEnEspanolEInglesYLasAntiguasSiguenLeyendose()
    {
        var log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        await Sweep(new LakeFactory(("src-1", new LakeClient()), ("src-2", new LakeClient())), log,
            rows: [("pipe-a", "src-1", Newest), ("pipe-b", "src-2", Day(15))]);
        log.LogSystem("snapshot-retention.sweep", "Pipeline pipe-old: 3 snapshot(s) origen eliminados (antigüedad 7d, piso 14).",
            "pipe-old", null, "info", "Activity.SnapshotRetention.Sweep", "pipe-old", 3, 7, 14);

        var all = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir })).Query(new ActivityLogFilter());
        string Render(string pipelineId, string culture) =>
            In(culture, () => EventText.Render(L, all.Single(e => e.Action == "snapshot-retention.sweep" && e.PipelineId == pipelineId)));

        Assert.Equal($"Pipeline pipe-a: 10 source snapshot(s) deleted, from {Day(1)} to {Day(10)} (age 7d, floor {K}).", Render("pipe-a", "en"));
        Assert.Equal($"Pipeline pipe-a: 10 snapshot(s) origen eliminados, de {Day(1)} a {Day(10)} (antigüedad 7d, piso {K}).", Render("pipe-a", "es"));
        Assert.Equal($"Pipeline pipe-b: 1 source snapshot deleted, {Day(1)} (age 7d, floor {K}).", Render("pipe-b", "en"));
        Assert.Equal($"Pipeline pipe-b: 1 snapshot origen eliminado, {Day(1)} (antigüedad 7d, piso {K}).", Render("pipe-b", "es"));
        Assert.Equal("Pipeline pipe-old: 3 source snapshot(s) deleted (age 7d, floor 14).", Render("pipe-old", "en"));
    }

    // --- (b) apagado durante el barrido ---

    // El apagado llega tras borrar 3 carpetas: o el siguiente borrado lanza la cancelación (como el
    // SDK) o vuelve sin más y es el bucle quien la ve. En ambos casos: sin errores, lo borrado anotado
    // con su rango y el segundo almacén ni se abre.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Apagado_ABorrarAMedias_AnotaLoBorradoSinErroresYNoSigueConOtrosPipelines(bool throwWhenCancelled)
    {
        using var cts = new CancellationTokenSource();
        var lake = new LakeClient { CancelAfter = 3, Cancel = cts, ThrowWhenCancelled = throwWhenCancelled };
        var other = new LakeClient();
        var factory = new LakeFactory(("src-1", lake), ("src-2", other));
        var activity = new RecordingActivityLog();

        var result = await Sweep(factory, activity, cancellationToken: cts.Token,
            rows: [("pipe-a", "src-1", Newest), ("pipe-b", "src-2", Newest)]);

        Assert.Equal([Day(1), Day(2), Day(3)], lake.DeletedFolders);
        Assert.Equal(3, result.Deleted);
        Assert.DoesNotContain(activity.Entries, e => e.Action == "snapshot-retention.error");
        var entry = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.sweep" && e.Message.StartsWith("Pipeline pipe-a:"));
        Assert.Equal($"Pipeline pipe-a: 3 snapshot(s) origen eliminados, de {Day(1)} a {Day(3)} (antigüedad 7d, piso {K}).", entry.Message);
        Assert.Equal(["src-1"], factory.Opened);
        Assert.Empty(other.DeletedFolders);
    }

    // Un OperationCanceledException con el token sin cancelar (p. ej. un timeout de red) es un fallo
    // de esa carpeta: se anota y el barrido sigue.
    [Fact]
    public async Task CancelacionSinApagado_EsUnFalloDeLaCarpetaYElBarridoSigue()
    {
        var lake = new LakeClient { FailOn = { [Day(5)] = () => new TaskCanceledException("timeout de red") } };
        var other = new LakeClient();
        var activity = new RecordingActivityLog();

        var result = await Sweep(new LakeFactory(("src-1", lake), ("src-2", other)), activity,
            rows: [("pipe-a", "src-1", Newest), ("pipe-b", "src-2", Newest)]);

        Assert.Equal(19, result.Deleted);
        Assert.Equal(Snapshots.Take(10).Where(s => s != Day(5)), lake.DeletedFolders);
        Assert.Equal(Snapshots.Take(10), other.DeletedFolders);
        var failure = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.error");
        Assert.Equal($"Pipeline pipe-a: no se pudo borrar snapshot {Day(5)}: timeout de red", failure.Message);
    }

    // El host del barrido: un apagado (el token del barrido cancelado) no anota error ni alerta,
    // tanto si el servicio lo absorbe a mitad de un pipeline como si la cancelación le llega al host.
    [Fact]
    public async Task Host_ApagadoMientrasListaElLago_NiErrorNiAlerta()
    {
        var lake = new LakeClient { BlockOnList = true };
        var host = CreateHost(new NoJobs(), new LakeFactory(("src-1", lake)), out var activity, out var webhook,
            ("pipe-a", "src-1", Newest));

        await host.StartAsync(CancellationToken.None);
        await lake.Listing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await host.StopAsync(CancellationToken.None);

        Assert.True(host.ExecuteTask!.IsCompleted);
        Assert.False(host.ExecuteTask.IsFaulted);
        Assert.DoesNotContain(activity.Entries, e => e.Action == "snapshot-retention.error");
        Assert.Empty(webhook.Bodies);
    }

    [Fact]
    public async Task Host_CancelacionQueLlegaAlHost_NiErrorNiAlerta()
    {
        using var cts = new CancellationTokenSource();
        var host = CreateHost(new CancellingJobs(cts), new LakeFactory(("src-1", new LakeClient())), out var activity, out var webhook,
            ("pipe-a", "src-1", Newest));

        await host.StartAsync(cts.Token);
        await host.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(host.ExecuteTask.IsFaulted);
        Assert.Empty(activity.Entries);
        Assert.Empty(webhook.Bodies);
    }

    // --- helpers ---

    private static T In<T>(string culture, Func<T> run)
    {
        var (previous, previousUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return run();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (previous, previousUi);
        }
    }

    private static Task<SnapshotRetentionSweepResult> Sweep(
        LakeFactory factory,
        IActivityLog activity,
        ILogger<SnapshotRetentionService>? logger = null,
        CancellationToken cancellationToken = default,
        params (string Id, string SourceId, string? LastProcessed)[] rows) =>
        new SnapshotRetentionService(
                new PipelinesWithState(rows),
                new NoJobs(),
                factory,
                activity,
                logger ?? NullLogger<SnapshotRetentionService>.Instance)
            .SweepAsync(
                Now,
                new AppSettings
                {
                    SourceSnapshotRetentionDays = 7,
                    SourceSnapshotRetentionDryRun = false,
                    SourceSnapshotRetentionRequireParquet = false,
                },
                cancellationToken);

    private SnapshotRetentionSweepService CreateHost(
        IJobService jobs,
        LakeFactory factory,
        out RecordingActivityLog activity,
        out RecordingWebhookHandler webhook,
        params (string Id, string SourceId, string? LastProcessed)[] rows)
    {
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir, AlertWebhookUrl = "https://hook.example/snapshots" });
        activity = new RecordingActivityLog();
        webhook = new RecordingWebhookHandler();
        var retention = new SnapshotRetentionService(
            new PipelinesWithState(rows), jobs, factory, activity, NullLogger<SnapshotRetentionService>.Instance);
        return new SnapshotRetentionSweepService(
            options,
            new SettingsStore(options),
            retention,
            new AlertService(options, new SettingsStore(options), NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(webhook)),
            NullLogger<SnapshotRetentionSweepService>.Instance,
            activity);
    }

    private class NoJobs : IJobService
    {
        public virtual IReadOnlyList<Job> ListRunning() => [];
        public Job Create(Job job) => throw new NotSupportedException();
        public Job? Get(string id) => throw new NotSupportedException();
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            throw new NotSupportedException();
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => throw new NotSupportedException();
        public Job? Update(string id, Job job) => throw new NotSupportedException();
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new NotSupportedException();
    }

    // El apagado llega justo cuando el barrido empieza: cancela el token del host y lanza la cancelación.
    private sealed class CancellingJobs(CancellationTokenSource cts) : NoJobs
    {
        public override IReadOnlyList<Job> ListRunning()
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
    }

    private sealed class PipelinesWithState((string Id, string SourceId, string? LastProcessed)[] rows) : IPipelineService
    {
        private readonly List<Pipeline> _pipelines = rows
            .Select(r => new Pipeline { Id = r.Id, Name = r.Id, SourceId = r.SourceId, DestinationId = "dst-1", Enabled = true })
            .ToList();

        public IReadOnlyList<Pipeline> List() => _pipelines;
        public Pipeline? Get(string id) => _pipelines.FirstOrDefault(p => p.Id == id);
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => new()
        {
            PipelineId = pipelineId,
            LastProcessedSnapshot = rows.First(r => r.Id == pipelineId).LastProcessed,
            Tables = new() { ["custtable"] = new TableState() },
        };
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    // Un cliente por conexión (cada una es su propio almacén); anota qué conexiones se abren.
    private sealed class LakeFactory(params (string SourceId, LakeClient Client)[] lakes) : IAdlsClientFactory
    {
        public List<string> Opened { get; } = [];

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default)
        {
            Opened.Add(connectionId);
            return Task.FromResult<IAdlsClient>(lakes.Single(l => l.SourceId == connectionId).Client);
        }

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class LakeClient : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];

        // Carpetas cuyo borrado falla, con la excepción que lanza.
        public Dictionary<string, Func<Exception>> FailOn { get; } = new(StringComparer.Ordinal);

        // Tras borrar CancelAfter carpetas cancela Cancel; si ThrowWhenCancelled, el siguiente
        // borrado lanza la cancelación como el SDK; si no, borra sin mirarla.
        public int CancelAfter { get; init; }
        public CancellationTokenSource? Cancel { get; init; }
        public bool ThrowWhenCancelled { get; init; }

        // El listado se queda esperando hasta que se cancele su token (avisa en Listing al empezar).
        public bool BlockOnList { get; init; }
        public TaskCompletionSource Listing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(Settled);

        public async Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default)
        {
            if (BlockOnList)
            {
                Listing.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Snapshots;
        }

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default)
        {
            if (ThrowWhenCancelled)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (FailOn.TryGetValue(snapshotFolder, out var failure))
            {
                throw failure();
            }

            DeletedFolders.Add(snapshotFolder);
            if (Cancel is not null && DeletedFolders.Count == CancelAfter)
            {
                Cancel.Cancel();
            }

            return Task.CompletedTask;
        }

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));
        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<string> StreamEntityCsvLinesAsync(string snapshot, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }
}
