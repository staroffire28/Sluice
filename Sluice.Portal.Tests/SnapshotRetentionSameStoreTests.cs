using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// D6: "misma fuente" es el mismo almacén físico (cuenta + container), no el mismo id de conexión. Dos
// conexiones de origen al mismo container comparten suelo, omisión por job en ejecución y pasada; una
// conexión cuya ubicación no se resuelve cuenta en todos los almacenes, para no purgar de más.
public sealed partial class SnapshotRetentionSharedSourceTests
{
    // B procesó hasta el 20 de mayo: 20 procesados, piso 14, los 6 más viejos superan los 7 días.
    // Propiedad, no campo: el orden de inicialización entre ficheros de la clase parcial no está definido.
    private static string BehindB => Snapshots[19];

    [Fact]
    public async Task MismoContainer_OtraConexionAtrasada_ElSueloEsElSuyo()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"));
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", BehindB));

        Assert.Equal(6, result.Deleted);
        Assert.Equal(Snapshots.Take(6), store.Client("conn-1").DeletedFolders);
    }

    [Fact]
    public async Task MismoContainer_OtraConexionSinEstado_NoSePurga()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"));
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", null));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(store.Client("conn-1").DeletedFolders);
    }

    // La misma cuenta, escrita con la clave alternativa storage_account, sigue siendo el mismo almacén.
    [Fact]
    public async Task MismoContainer_BackfillPendienteDeLaOtraConexion_EsSuelo()
    {
        var conn2 = Adls("conn-2", "lake", "dataverse");
        conn2.Config.Remove("account");
        conn2.Config["storage_account"] = "lake";
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), conn2);
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", Newest, backfillFrom: "2026-05-05T08.00.00Z"));

        Assert.Equal(4, result.Deleted);
        Assert.Equal(Snapshots.Take(4), store.Client("conn-1").DeletedFolders);
    }

    [Fact]
    public async Task MismoContainer_JobEnCursoEnLaOtraConexion_SeOmiteElAlmacen()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"));
        var result = await SweepStores(store, "pipe-b", dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", Newest));

        Assert.Equal(0, result.Deleted);
        Assert.Equal(1, result.PipelinesSkippedRunning);
        Assert.Empty(store.Client("conn-1").DeletedFolders);
    }

    [Fact]
    public async Task MismoContainer_DosConexiones_SeBarreUnaVez()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"));
        var result = await SweepStores(store, null, dryRun: true,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", Newest));

        Assert.Equal(10, result.WouldDelete);
    }

    [Theory]
    [InlineData("lake", "dataverse-b")]
    [InlineData("otherlake", "dataverse")]
    public async Task OtroContainerOCuenta_SonIndependientes(string accountB, string containerB)
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", accountB, containerB));
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", "2026-05-03T08.00.00Z"));

        // A purga con su suelo; B, con 3 procesados, no llega al piso de 14.
        Assert.Equal(10, result.Deleted);
        Assert.Equal(Snapshots.Take(10), store.Client("conn-1").DeletedFolders);
        Assert.Empty(store.Client("conn-2").DeletedFolders);
    }

    // Una conexión que no se puede resolver podría apuntar a este container: sus pipelines siguen
    // siendo suelo y su pasada falla como antes, sin borrar nada.
    [Theory]
    [InlineData("borrada")]
    [InlineData("sin-container")]
    [InlineData("cuenta-invalida")]
    public async Task ConexionIrresoluble_CuentaComoMismoAlmacen(string fallo)
    {
        Connection? conn2 = fallo == "borrada" ? null : Adls("conn-2", "lake", "dataverse");
        if (fallo == "sin-container")
        {
            conn2!.Config.Remove("container");
        }
        else if (fallo == "cuenta-invalida")
        {
            conn2!.Config["account"] = "https://lake.dfs.core.windows.net";
        }

        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), conn2);
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", BehindB));

        Assert.Equal(6, result.Deleted);
        Assert.Equal(Snapshots.Take(6), store.Client("conn-1").DeletedFolders);
    }

    [Fact]
    public async Task ConexionIrresolubleSinEstado_NoSePurgaNada()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), null);
        var result = await SweepStores(store, null, dryRun: false,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", null));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(store.Client("conn-1").DeletedFolders);
    }

    // Con la certificación activa, una conexión ilegible sigue bloqueando la purga en los almacenes
    // donde cuenta, pero se avisa como omisión a nombre del pipeline de esa conexión (no como fallo
    // del pipeline que inició la pasada) y una sola vez por barrido, no una por almacén.
    [Fact]
    public async Task ConexionIrresolubleConCertificacion_BloqueaYSeAvisaUnaVezANombreDeSuPipeline()
    {
        var conn2 = Adls("conn-2", "lake", "dataverse");
        conn2.Config["account"] = "https://lake.dfs.core.windows.net";
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), conn2, Adls("conn-3", "lake", "other"))
        {
            Parquet =
            {
                ["conn-1"] = new HashSet<string> { "pipe-a/custtable.parquet" },
                ["conn-3"] = new HashSet<string> { "pipe-c/custtable.parquet" },
            },
        };
        var activity = new RecordingActivityLog();
        var result = await SweepStores(store, null, dryRun: false, requireParquet: true, activity,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", BehindB),
            Row("pipe-c", "conn-3", Newest));

        Assert.Equal(0, result.Deleted);
        Assert.Empty(store.Client("conn-1").DeletedFolders);
        Assert.Empty(store.Client("conn-3").DeletedFolders);
        var skip = Assert.Single(activity.Entries, e => e.Action == "snapshot-retention.skip");
        Assert.StartsWith("Pipeline pipe-b:", skip.Message);
        Assert.Equal("warning", skip.Level);
        Assert.DoesNotContain(activity.Entries, e =>
            e.Action == "snapshot-retention.error" && (e.Message.Contains("pipe-a") || e.Message.Contains("pipe-c")));
    }

    // Con la certificación activa, el parquet de cada pipeline se busca en el almacén de su propia
    // conexión, no en el de la conexión que inició la pasada.
    [Fact]
    public async Task MismoContainer_CertificaCadaPipelineEnSuPropioParquet()
    {
        var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"))
        {
            Parquet =
            {
                ["conn-1"] = new HashSet<string> { "pipe-a/custtable.parquet" },
                ["conn-2"] = new HashSet<string> { "pipe-b/custtable.parquet" },
            },
        };
        var result = await SweepStores(store, null, dryRun: false, requireParquet: true,
            Row("pipe-a", "conn-1", Newest),
            Row("pipe-b", "conn-2", Newest));

        Assert.Equal(10, result.Deleted);
        Assert.Equal(0, result.PipelinesSkippedCertification);
    }

    // El catálogo de A pinta como elegibles exactamente las carpetas que el barrido purgaría.
    [Fact]
    public async Task Catalogo_DosConexionesAlMismoContainer_CoincideConElBarrido()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "sluice-same-store-" + Guid.NewGuid().ToString("N"));
        DataDirectoryInitializer.EnsureLayout(dataDir);
        try
        {
            var options = Options.Create(new AppOptions { DataDir = dataDir });
            var settings = new SettingsStore(options);
            var pipelines = new PipelinesWithStates(
                Row("pipe-a", "conn-1", Newest),
                Row("pipe-b", "conn-2", BehindB));
            var store = new StoreFactory(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"));
            var catalog = await new SnapshotCatalogService(options, pipelines, store, settings).GetCatalogAsync("pipe-a");

            var sweep = await new SnapshotRetentionService(
                    pipelines,
                    new RunningJobs(null),
                    store,
                    new RecordingActivityLog(),
                    NullLogger<SnapshotRetentionService>.Instance)
                .SweepAsync(DateTimeOffset.UtcNow, settings.Get() with
                {
                    SourceSnapshotRetentionDryRun = true,
                    SourceSnapshotRetentionRequireParquet = false,
                });

            Assert.Equal(6, sweep.WouldDelete);
            Assert.Equal(sweep.WouldDelete, catalog.EligibleRetentionPurgeCount);
            Assert.Equal(
                Snapshots.Take(6),
                catalog.Snapshots
                    .Where(s => s.RetentionDisposition == SnapshotRetentionService.DispositionEligible)
                    .Select(s => s.Name));
        }
        finally
        {
            Directory.Delete(dataDir, recursive: true);
        }
    }

    // Resolución real de la ubicación, sin descifrar: GetUnmasked falla si se usa.
    [Fact]
    public void ClaveDeAlmacen_SeLeeDeLaConexionGuardadaSinDescifrar()
    {
        var factory = new AdlsClientFactory(
            new StoredOnlyResolver(Adls("conn-1", "lake", "dataverse"), Adls("conn-2", "lake", "dataverse"), Adls("conn-3", "lake", "other")),
            Options.Create(new AppOptions()));

        Assert.NotNull(factory.SnapshotStoreKey("conn-1"));
        Assert.Equal(factory.SnapshotStoreKey("conn-1"), factory.SnapshotStoreKey("conn-2"));
        Assert.NotEqual(factory.SnapshotStoreKey("conn-1"), factory.SnapshotStoreKey("conn-3"));
        Assert.Null(factory.SnapshotStoreKey("borrada"));
    }

    [Fact]
    public void ClaveDeAlmacen_StoreIlegible_EsNull()
    {
        var factory = new AdlsClientFactory(new ThrowingResolver(), Options.Create(new AppOptions()));

        Assert.Null(factory.SnapshotStoreKey("conn-1"));
    }

    private static Connection Adls(string id, string account, string container) => new()
    {
        Id = id,
        Name = id,
        Role = ConnectionRole.Source,
        Type = "adls",
        Config = new(StringComparer.OrdinalIgnoreCase)
        {
            ["account"] = account,
            ["container"] = container,
            ["tenant_id"] = "tenant",
            ["client_id"] = "client",
            ["client_secret"] = "enc:cifrado",
        },
    };

    private static (string Id, string SourceId, PipelineState? State) Row(
        string id, string sourceId, string? lastProcessed, string? backfillFrom = null) =>
        (id, sourceId, new PipelineState
        {
            PipelineId = id,
            LastProcessedSnapshot = lastProcessed,
            Tables = new() { ["custtable"] = new TableState() },
            PendingBackfill = backfillFrom is null ? new() : new() { ["custtable"] = backfillFrom },
        });

    private static Task<SnapshotRetentionSweepResult> SweepStores(
        StoreFactory store,
        string? running,
        bool dryRun,
        params (string Id, string SourceId, PipelineState? State)[] rows) =>
        SweepStores(store, running, dryRun, requireParquet: false, rows);

    private static Task<SnapshotRetentionSweepResult> SweepStores(
        StoreFactory store,
        string? running,
        bool dryRun,
        bool requireParquet,
        params (string Id, string SourceId, PipelineState? State)[] rows) =>
        SweepStores(store, running, dryRun, requireParquet, new RecordingActivityLog(), rows);

    private static Task<SnapshotRetentionSweepResult> SweepStores(
        StoreFactory store,
        string? running,
        bool dryRun,
        bool requireParquet,
        RecordingActivityLog activity,
        params (string Id, string SourceId, PipelineState? State)[] rows) =>
        new SnapshotRetentionService(
                new PipelinesWithStates(rows),
                new RunningJobs(running),
                store,
                activity,
                NullLogger<SnapshotRetentionService>.Instance)
            .SweepAsync(Now, new AppSettings
            {
                SourceSnapshotRetentionDays = 7,
                SourceSnapshotRetentionDryRun = dryRun,
                SourceSnapshotRetentionRequireParquet = requireParquet,
            });

    private sealed class PipelinesWithStates(params (string Id, string SourceId, PipelineState? State)[] rows) : IPipelineService
    {
        private readonly List<Pipeline> _pipelines = rows
            .Select(r => new Pipeline { Id = r.Id, Name = r.Id, SourceId = r.SourceId, DestinationId = "dst-1", Enabled = true })
            .ToList();

        public IReadOnlyList<Pipeline> List() => _pipelines;
        public Pipeline? Get(string id) => _pipelines.FirstOrDefault(p => p.Id == id);
        public PipelineState GetState(string pipelineId) => rows.First(r => r.Id == pipelineId).State!;
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    // Un cliente por almacén: las conexiones con la misma clave (resolución real) comparten el lago.
    // Una conexión que no existe o no se resuelve falla al abrirse, como la factoría real.
    private sealed class StoreFactory : IAdlsClientFactory
    {
        private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
        private readonly Dictionary<string, RecordingAdlsClient> _lakes = new(StringComparer.Ordinal);

        public StoreFactory(Connection a, Connection? b, Connection? c = null)
        {
            _connections[a.Id] = a;
            if (b is not null)
            {
                _connections[b.Id] = b;
            }

            if (c is not null)
            {
                _connections[c.Id] = c;
            }
        }

        // Parquet consolidado por conexión (solo con la certificación activa).
        public Dictionary<string, IReadOnlySet<string>> Parquet { get; } = new(StringComparer.Ordinal);

        public RecordingAdlsClient Client(string connectionId)
        {
            var key = SnapshotStoreKey(connectionId)
                ?? throw new InvalidOperationException($"Source connection '{connectionId}' cannot be opened.");
            if (!_lakes.TryGetValue(key, out var lake))
            {
                lake = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
                _lakes[key] = lake;
            }

            return lake;
        }

        public string? SnapshotStoreKey(string connectionId) =>
            AdlsClientFactory.SnapshotStoreKey(_connections.GetValueOrDefault(connectionId), null);

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(Client(connectionId));

        // Como la factoría real: el almacén de parquet de una conexión que no se resuelve no se abre.
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            SnapshotStoreKey(connectionId) is null
                ? throw new InvalidOperationException($"Source connection '{connectionId}' cannot be opened.")
                : Task.FromResult<IParquetStore>(new ConsolidatedStore(Parquet.GetValueOrDefault(connectionId) ?? new HashSet<string>()));

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class StoredOnlyResolver(params Connection[] connections) : IConnectionResolver
    {
        public Connection? GetUnmasked(string id) => throw new InvalidOperationException("No debe descifrar.");
        public Connection? GetStored(string id) => connections.FirstOrDefault(c => c.Id == id);
    }

    private sealed class ThrowingResolver : IConnectionResolver
    {
        public Connection? GetUnmasked(string id) => throw new IOException("connections ilegible");
        public Connection? GetStored(string id) => throw new IOException("connections ilegible");
    }
}
