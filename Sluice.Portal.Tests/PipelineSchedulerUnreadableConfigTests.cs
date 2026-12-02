using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// F4: el orquestador avisa una vez por fichero de pipeline o conexión que se confirma ilegible (una
// alerta y una entrada de actividad), y otra vez si se repara y vuelve a romperse. Los jobs no alertan
// y un worker no avisa de nada.
public sealed partial class PipelineSchedulerServiceTests
{
    private readonly UnreadableFileRegistry _unreadable = new();

    private PipelineStore UnreadablePipelineStore() => new(_options, unreadable: _unreadable);

    private ConnectionStore UnreadableConnectionStore(IOptions<AppOptions>? options = null) =>
        new(options ?? _options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()), unreadable: _unreadable);

    private PipelineSchedulerService CreateUnreadableService(IOptions<AppOptions>? options = null)
    {
        options ??= _options;
        var settings = new SettingsStore(options);
        var tasks = new TaskStore(options, settings);
        var alerts = new AlertService(options, settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(_webhook));
        var deadman = new DeadmanService(options, new RecordingHttpClientFactory(new RecordingWebhookHandler()), NullLogger<DeadmanService>.Instance);

        return new PipelineSchedulerService(
            options,
            settings,
            _pipelines,
            _orchestration,
            _jobs,
            alerts,
            deadman,
            _catalog,
            new StubAdlsFactory(_adls),
            NullLogger<PipelineSchedulerService>.Instance,
            _activity,
            new OrphanedJobWatchdog(_jobs, tasks),
            new QueueStallWatch(tasks, new WorkerRegistry(options), settings, _time),
            new RunQueueService(_runQueue, new RecordingAuditLog()),
            new PipelineStateStore(options),
            _heartbeat,
            _disk,
            unreadableFiles: _unreadable,
            connections: UnreadableConnectionStore(options));
    }

    // JSON inválido sin tocar desde hace 5 min: confirmado en cuanto un listado lo ve.
    private string SeedCorrupt(string folder, string name)
    {
        var path = Path.Combine(_dataDir, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ no es json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        return path;
    }

    private IReadOnlyList<string> UnreadableAlerts() =>
        _webhook.Bodies.Where(b => b.Contains("ventas.json", StringComparison.Ordinal) || b.Contains("origen.json", StringComparison.Ordinal)
            || b.Contains("job-roto.json", StringComparison.Ordinal)).ToList();

    [Fact]
    public async Task Pipeline_ilegible_confirmado_alerta_una_sola_vez_aunque_pasen_varios_tics()
    {
        var store = UnreadablePipelineStore();
        SeedCorrupt("pipelines", "ventas.json");
        var service = CreateUnreadableService();

        for (var i = 0; i < 3; i++)
        {
            store.ListAll();
            await PollAsync(service);
        }

        var alert = Assert.Single(UnreadableAlerts());
        Assert.Contains("pipelines/ventas.json", alert, StringComparison.Ordinal);
        Assert.Contains("JsonException", alert, StringComparison.Ordinal);
        Assert.DoesNotContain(_dataDir.Replace("\\", "\\\\"), alert, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_dataDir, alert, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("no es json", alert, StringComparison.OrdinalIgnoreCase);

        var entry = Assert.Single(_activity.Entries, e => e.Action == "config.unreadable");
        Assert.Equal("error", entry.Level);
        Assert.Contains("pipelines/ventas.json", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(_dataDir, entry.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pipeline_reparado_y_roto_otra_vez_vuelve_a_alertar()
    {
        var store = UnreadablePipelineStore();
        var path = SeedCorrupt("pipelines", "ventas.json");
        var service = CreateUnreadableService();
        store.ListAll();
        await PollAsync(service);

        store.Save(new PipelineModel { Id = "ventas", Name = "Ventas", SourceId = "src", DestinationId = "dst" });
        store.ListAll();
        await PollAsync(service);
        Assert.Single(UnreadableAlerts());

        SeedCorrupt("pipelines", "ventas.json");
        store.ListAll();
        await PollAsync(service);

        Assert.Equal(2, UnreadableAlerts().Count);
        Assert.Equal(2, _activity.Entries.Count(e => e.Action == "config.unreadable"));
        Assert.True(File.Exists(path));
    }

    // Reparado y roto otra vez entre dos sondeos (lo vieron los listados de la UI): es otro episodio.
    [Fact]
    public async Task Roto_otra_vez_entre_dos_sondeos_vuelve_a_alertar()
    {
        var store = UnreadablePipelineStore();
        SeedCorrupt("pipelines", "ventas.json");
        var service = CreateUnreadableService();
        store.ListAll();
        await PollAsync(service);

        store.Save(new PipelineModel { Id = "ventas", Name = "Ventas", SourceId = "src", DestinationId = "dst" });
        store.ListAll();
        SeedCorrupt("pipelines", "ventas.json");
        store.ListAll();
        await PollAsync(service);

        Assert.Equal(2, UnreadableAlerts().Count);
    }

    // Sin webhook configurado, el aviso del registro de actividad sale una sola vez, no en cada sondeo.
    [Fact]
    public async Task Sin_webhook_el_aviso_se_registra_una_sola_vez()
    {
        var noWebhook = Options.Create(new AppOptions { DataDir = _dataDir });
        var store = UnreadablePipelineStore();
        SeedCorrupt("pipelines", "ventas.json");
        var service = CreateUnreadableService(noWebhook);

        for (var i = 0; i < 3; i++)
        {
            store.ListAll();
            await PollAsync(service);
        }

        Assert.Empty(_webhook.Bodies);
        Assert.Single(_activity.Entries, e => e.Action == "config.unreadable");
    }

    // Las conexiones solo las listaba la UI: el tic del scheduler las lista también, así que una
    // conexión ilegible alerta sin nadie con el portal abierto.
    [Fact]
    public async Task Conexion_ilegible_alerta_desde_el_tic_sin_listados_de_la_UI()
    {
        SeedCorrupt("connections", "origen.json");
        var service = CreateUnreadableService();

        await PollAsync(service);
        await PollAsync(service);

        var alert = Assert.Single(UnreadableAlerts());
        Assert.Contains("connections/origen.json", alert, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Job_ilegible_no_alerta()
    {
        SeedCorrupt("jobs", "job-roto.json");
        var jobs = new JobStore(_options, unreadable: _unreadable);
        var service = CreateUnreadableService();

        jobs.ListIndex();
        await PollAsync(service);

        Assert.Single(_unreadable.Confirmed());
        Assert.Empty(UnreadableAlerts());
        Assert.DoesNotContain(_activity.Entries, e => e.Action == "config.unreadable");
    }

    [Fact]
    public async Task Un_worker_no_alerta_de_ficheros_ilegibles()
    {
        var workerOptions = Options.Create(new AppOptions
        {
            DataDir = _dataDir, AlertWebhookUrl = Webhook, ExecutionMode = "distributed", WorkerStage = "ingest",
        });
        SeedCorrupt("pipelines", "ventas.json");
        SeedCorrupt("connections", "origen.json");
        UnreadablePipelineStore().ListAll();
        var service = CreateUnreadableService(workerOptions);

        await PollAsync(service);

        Assert.Empty(UnreadableAlerts());
        Assert.DoesNotContain(_activity.Entries, e => e.Action == "config.unreadable");
    }
}
