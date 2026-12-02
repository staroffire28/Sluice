using System.Collections;
using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// R5 (borrado real): antes de cada borrado se relee si hay un job del almacén en curso y el suelo y el
// backfill compartidos (la red de seguridad, una lectura por carpeta), pero el análisis completo del
// almacén solo se repite cuando el suelo o el backfill han cambiado; con los mismos valores el
// resultado es el mismo. Las guardas de equivalencia fijan el resultado de la recomprobación completa
// por carpeta cuando el estado cambia a mitad del borrado (pasaban ya antes del cambio). El corte por
// un job que arranca a mitad lo fija SnapshotRetentionServiceSweepTests.SweepAsync_InterruptsDelete_WhenJobStartsRunningMidLoop.
public sealed class SnapshotRetentionPurgeRecheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 24, 12, 0, 0, TimeSpan.Zero);
    private const int Keep = SnapshotRetentionService.KeepLastProcessedSnapshots;
    private const string Settled = "2026-06-24T08.00.00Z";

    // Procesados 24 (1 a 24 de mayo), piso 14: con el suelo en el 24, sobran los 10 más viejos.
    private static readonly List<string> Snapshots = Enumerable.Range(1, Keep + 10)
        .Select(May)
        .Append(Settled)
        .ToList();

    private static string May(int day) => $"2026-05-{day:D2}T08.00.00Z";

    private static List<string> Mays(int from, int to) => Enumerable.Range(from, to - from + 1).Select(May).ToList();

    // --- coste: el análisis del almacén no se repite por carpeta con el estado estable ---

    [Fact]
    public async Task Borrado_ConMilesDeElegiblesYEstadoEstable_AnalizaUnaVezPeroRecompruebaJobsYEstadosPorCarpeta()
    {
        const int eligible = 2_000;
        var folders = new EnumerationCountingList(Folders(eligible));
        var lake = new Lake(folders);
        var jobs = new CountingJobs();
        var pipelines = new MutablePipelines(
            Row("pipe-a", "src-1", folders[^2]),
            Row("pipe-b", "src-1", folders[^2]));

        var result = await Sweep(lake, pipelines, jobs);

        Assert.Equal(eligible, result.Deleted);
        Assert.Equal(eligible, lake.DeletedFolders.Count);

        // Select recorre el listado una vez y Analyze dos: 3 por análisis. Antes se repetía en cada
        // carpeta (3 + 3·N recorridos de N carpetas: cuadrático); ahora solo el análisis inicial.
        Assert.Equal(3, folders.Enumerations);

        // Red de seguridad, intacta: un listado de jobs por carpeta (más el del inicio del barrido) y
        // las lecturas de suelo y backfill de los dos pipelines por carpeta (más las del análisis).
        Assert.Equal(1 + eligible, jobs.ListRunningCalls);
        Assert.Equal(4 + 4 * eligible, pipelines.GetStateCalls);
    }

    // eligible carpetas de más de 7 días por encima del piso, cada 5 minutos, más la asentada.
    private static List<string> Folders(int eligible)
    {
        var start = Now - TimeSpan.FromDays(200);
        return Enumerable.Range(0, eligible + Keep)
            .Select(i => start.AddMinutes(5 * i).ToString("yyyy-MM-dd'T'HH.mm.ss'Z'"))
            .Append(Settled)
            .ToList();
    }

    // --- equivalencia: el estado cambia a mitad del borrado ---

    [Fact]
    public async Task Borrado_SinCambios_BorraLasDiezElegiblesEnOrden()
    {
        var lake = new Lake(Snapshots);
        var activity = new RecordingActivityLog();

        var result = await Sweep(lake, new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24))), activity: activity);

        Assert.Equal(10, result.Deleted);
        Assert.Equal(Mays(1, 10), lake.DeletedFolders);
        Assert.Equal(
        [
            ("snapshot-retention.sweep", "Pipeline pipe-a: 10 snapshot(s) origen eliminados, de 2026-05-01T08.00.00Z a 2026-05-10T08.00.00Z (antigüedad 7d, piso 14).", "info"),
            ("snapshot-retention.sweep", "Retención snapshots origen: 10 carpeta(s) eliminadas (antigüedad 7d, piso 14).", "info"),
        ], activity.Entries);
    }

    // (a) Otro pipeline del almacén queda atrasado (vuelve al 20 de mayo): con 20 procesados solo
    // sobran 6; las que dejan de ser elegibles no se borran.
    [Fact]
    public async Task Borrado_ElSueloRetrocedeAMitad_NoBorraLasQueDejanDeSerElegibles()
    {
        var lake = new Lake(Snapshots);
        var activity = new RecordingActivityLog();
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(3)] = () => pipelines.Set(Row("pipe-b", "src-1", May(20)));

        var result = await Sweep(lake, pipelines, activity: activity);

        Assert.Equal(6, result.Deleted);
        Assert.Equal(Mays(1, 6), lake.DeletedFolders);
        Assert.Equal(
        [
            ("snapshot-retention.sweep", "Pipeline pipe-a: 6 snapshot(s) origen eliminados, de 2026-05-01T08.00.00Z a 2026-05-06T08.00.00Z (antigüedad 7d, piso 14).", "info"),
            ("snapshot-retention.sweep", "Retención snapshots origen: 6 carpeta(s) eliminadas (antigüedad 7d, piso 14).", "info"),
        ], activity.Entries);
    }

    // (b) Aparece un backfill pendiente desde el 6 de mayo: desde él, protegidas.
    [Fact]
    public async Task Borrado_ApareceUnBackfillAMitad_NoBorraDesdeElPrimerSnapshotARreleer()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(3)] = () => pipelines.Set(Row("pipe-a", "src-1", May(24), backfillFrom: May(6)));

        var result = await Sweep(lake, pipelines);

        Assert.Equal(5, result.Deleted);
        Assert.Equal(Mays(1, 5), lake.DeletedFolders);
    }

    // (c) El suelo avanza del 20 al 24 de mayo a mitad: pasarían a ser elegibles 7 a 10, pero no
    // estaban en la lista inicial y no se borran.
    [Fact]
    public async Task Borrado_ElSueloAvanzaAMitad_SoloBorraLasDeLaListaInicial()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(20)), Row("pipe-b", "src-1", May(20)));
        lake.AfterDelete[May(2)] = () =>
        {
            pipelines.Set(Row("pipe-a", "src-1", May(24)));
            pipelines.Set(Row("pipe-b", "src-1", May(24)));
        };

        var result = await Sweep(lake, pipelines);

        Assert.Equal(6, result.Deleted);
        Assert.Equal(Mays(1, 6), lake.DeletedFolders);
    }

    // (e) El suelo retrocede (solo sobran 1 a 4) y vuelve: tras volver se borra el resto, no se queda
    // con el conjunto del suelo atrasado.
    [Fact]
    public async Task Borrado_ElSueloRetrocedeYVuelve_BorraComoSiNoHubieraCambiado()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(3)] = () => pipelines.Set(Row("pipe-b", "src-1", May(18)));
        lake.AfterDelete[May(4)] = () => pipelines.Set(Row("pipe-b", "src-1", May(24)));

        var result = await Sweep(lake, pipelines);

        Assert.Equal(10, result.Deleted);
        Assert.Equal(Mays(1, 10), lake.DeletedFolders);
    }

    // (e) El suelo retrocede, se borra lo que sigue siendo elegible y se salta lo demás, y vuelve a
    // mitad de los saltos: la vuelta llega en una lectura de estado, no en un borrado.
    [Fact]
    public async Task Borrado_ElSueloRetrocedeYVuelveMientrasSeSaltan_RetomaElBorrado()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(2)] = () =>
        {
            pipelines.Set(Row("pipe-b", "src-1", May(18)));

            // Lecturas por carpeta: 2 de suelo y 2 de backfill. Tras borrar el 4 de mayo, el 5 y el 6
            // se saltan; la vuelta llega con las lecturas del 7.
            pipelines.OnGetStateCall(4 * 4 + 1, () => pipelines.Set(Row("pipe-b", "src-1", May(24))));
        };

        var result = await Sweep(lake, pipelines);

        Assert.Equal([.. Mays(1, 4), .. Mays(7, 10)], lake.DeletedFolders);
        Assert.Equal(8, result.Deleted);
    }

    // (e) Aparece un backfill y desaparece: vuelve a borrarse todo.
    [Fact]
    public async Task Borrado_ElBackfillApareceYDesaparece_BorraComoSiNoHubieraCambiado()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(3)] = () => pipelines.Set(Row("pipe-a", "src-1", May(24), backfillFrom: May(5)));
        lake.AfterDelete[May(4)] = () => pipelines.Set(Row("pipe-a", "src-1", May(24)));

        var result = await Sweep(lake, pipelines);

        Assert.Equal(10, result.Deleted);
        Assert.Equal(Mays(1, 10), lake.DeletedFolders);
    }

    // Un pipeline del almacén pierde el estado a mitad: suelo null, no se borra nada más.
    [Fact]
    public async Task Borrado_UnPipelinePierdeElEstadoAMitad_NoBorraNadaMas()
    {
        var lake = new Lake(Snapshots);
        var pipelines = new MutablePipelines(Row("pipe-a", "src-1", May(24)), Row("pipe-b", "src-1", May(24)));
        lake.AfterDelete[May(3)] = () => pipelines.Set(Row("pipe-b", "src-1", null));

        var result = await Sweep(lake, pipelines);

        Assert.Equal(3, result.Deleted);
        Assert.Equal(Mays(1, 3), lake.DeletedFolders);
    }

    // --- helpers ---

    private static Task<SnapshotRetentionSweepResult> Sweep(
        Lake lake,
        MutablePipelines pipelines,
        CountingJobs? jobs = null,
        RecordingActivityLog? activity = null) =>
        new SnapshotRetentionService(
                pipelines,
                jobs ?? new CountingJobs(),
                new LakeFactory(lake),
                activity ?? new RecordingActivityLog(),
                NullLogger<SnapshotRetentionService>.Instance)
            .SweepAsync(Now, new AppSettings
            {
                SourceSnapshotRetentionDays = 7,
                SourceSnapshotRetentionDryRun = false,
                SourceSnapshotRetentionRequireParquet = false,
            });

    private static (string Id, string SourceId, PipelineState State) Row(
        string id, string sourceId, string? lastProcessed, string? backfillFrom = null) =>
        (id, sourceId, new PipelineState
        {
            PipelineId = id,
            LastProcessedSnapshot = lastProcessed,
            Tables = new() { ["custtable"] = new TableState() },
            PendingBackfill = backfillFrom is null ? new() : new() { ["custtable"] = backfillFrom },
        });

    // Cuenta los recorridos completos del listado del lago (cada uno, un análisis de N carpetas).
    private sealed class EnumerationCountingList(List<string> items) : IReadOnlyList<string>
    {
        public int Enumerations { get; private set; }
        public int Count => items.Count;
        public string this[int index] => items[index];

        public IEnumerator<string> GetEnumerator()
        {
            Enumerations++;
            return items.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    // Cuenta los listados de jobs en curso; nunca hay ninguno.
    private sealed class CountingJobs : IJobService
    {
        public int ListRunningCalls { get; private set; }

        public IReadOnlyList<Job> ListRunning()
        {
            ListRunningCalls++;
            return [];
        }

        public Job Create(Job job) => throw new NotSupportedException();
        public Job? Get(string id) => throw new NotSupportedException();
        public IReadOnlyList<Job> List(int page = 1, int pageSize = 20, string? pipelineId = null, JobStatus? status = null, DateRange? range = null) =>
            throw new NotSupportedException();
        public int Count(string? pipelineId = null, JobStatus? status = null, DateRange? range = null) => throw new NotSupportedException();
        public Job? Update(string id, Job job) => throw new NotSupportedException();
        public void AppendEvent(string jobId, EventLevel level, string message) => throw new NotSupportedException();
    }

    // Estados que el test cambia a mitad del barrido; cuenta las lecturas (en producción, un fichero
    // en disco por lectura) y puede cambiar un estado justo antes de una lectura concreta.
    private sealed class MutablePipelines : IPipelineService
    {
        private readonly List<Pipeline> _pipelines;
        private readonly Dictionary<string, PipelineState> _states = new(StringComparer.Ordinal);
        private int _triggerAt;
        private Action? _trigger;

        public MutablePipelines(params (string Id, string SourceId, PipelineState State)[] rows)
        {
            _pipelines = rows
                .Select(r => new Pipeline { Id = r.Id, Name = r.Id, SourceId = r.SourceId, DestinationId = "dst-1", Enabled = true })
                .ToList();
            foreach (var row in rows)
            {
                _states[row.Id] = row.State;
            }
        }

        public int GetStateCalls { get; private set; }

        public void Set((string Id, string SourceId, PipelineState State) row) => _states[row.Id] = row.State;

        // Ejecuta trigger antes de la lectura número GetStateCalls + afterCalls.
        public void OnGetStateCall(int afterCalls, Action trigger)
        {
            _triggerAt = GetStateCalls + afterCalls;
            _trigger = trigger;
        }

        public IReadOnlyList<Pipeline> List() => _pipelines;
        public Pipeline? Get(string id) => _pipelines.FirstOrDefault(p => p.Id == id);

        public PipelineState GetState(string pipelineId)
        {
            GetStateCalls++;
            if (_trigger is not null && GetStateCalls == _triggerAt)
            {
                var trigger = _trigger;
                _trigger = null;
                trigger();
            }

            return _states[pipelineId];
        }

        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => [];
    }

    private sealed class LakeFactory(Lake lake) : IAdlsClientFactory
    {
        public string? SnapshotStoreKey(string connectionId) => connectionId;

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(lake);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    // El listado no cambia al borrar (como el del cliente real, que es una copia); tras borrar una
    // carpeta puede cambiar el estado de los pipelines.
    private sealed class Lake(IReadOnlyList<string> snapshots) : IAdlsClient
    {
        public List<string> DeletedFolders { get; } = [];
        public Dictionary<string, Action> AfterDelete { get; } = new(StringComparer.Ordinal);

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(Settled);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default)
        {
            DeletedFolders.Add(snapshotFolder);
            if (AfterDelete.TryGetValue(snapshotFolder, out var after))
            {
                after();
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
