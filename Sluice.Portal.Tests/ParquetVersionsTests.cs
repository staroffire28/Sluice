using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Versiones del parquet consolidado: publicación validada que archiva la copia anterior, puntos de
// restauración por snapshot (qué hace cada tabla, poda por días, restaurar con estado rebobinado y
// re-sync) y borrado en el reset.
public sealed partial class ParquetVersionsTests : IDisposable
{
    private const string PipelineId = "pipe-v";
    private const string Entity = "custtable";

    private static readonly CdmEntitySchema Schema = new()
    {
        EntityName = Entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
        ],
    };

    private static readonly DateTimeOffset Now = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private const string S0 = "2026-06-30T08.25.48Z";
    private const string S1 = "2026-07-01T08.25.48Z";
    private const string S2 = "2026-07-01T20.25.48Z";
    private const string S3 = "2026-07-05T20.25.48Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pqversions-" + Guid.NewGuid().ToString("N"));
    private readonly IParquetStore _store;
    private readonly RecordingAuditLog _audit = new();

    public ParquetVersionsTests()
    {
        Directory.CreateDirectory(_dataDir);
        _store = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Publishing_over_an_existing_consolidated_keeps_it_as_a_version_with_its_state()
    {
        await PublishAsync(rows: 2);
        var previousTable = new TableState { RowCount = 2, LastSnapshot = "2026-07-01T08.25.48Z" };

        await PublishAsync(rows: 3, new ParquetVersion { ReplacedByJobId = "job-2", Table = previousTable, PipelineSnapshot = "2026-07-01T20.25.48Z" });

        Assert.Equal(3, await _store.CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity)));
        var version = Assert.Single(await VersionsAsync(Entity));
        Assert.Equal("job-2", version.ReplacedByJobId);
        Assert.Equal(2, version.Table!.RowCount);
        Assert.Equal("2026-07-01T20.25.48Z", version.PipelineSnapshot);
        Assert.Null(version.SchemaJson);
        Assert.Equal("{\"rows\":2}", (await ParquetVersions.GetAsync(_store, PipelineId, Entity, version.Id))!.SchemaJson);
        Assert.Equal(2, await _store.CountParquetRowsAsync(ParquetVersions.ParquetPath(PipelineId, Entity, version.Id)));
    }

    // Una subida que no llega entera no sustituye nada: el anterior sigue siendo el vigente.
    [Fact]
    public async Task A_publish_whose_upload_has_the_wrong_row_count_keeps_the_previous_one()
    {
        await PublishAsync(rows: 2);
        var local = await LocalParquetAsync(rows: 3);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ParquetVersions.PublishAsync(
            _store, PipelineId, Entity, local, expectedRows: 4, "{}", new ParquetVersion(), Now));

        Assert.Contains("se conserva el anterior", error.Message);
        Assert.Equal(2, await _store.CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity)));
        Assert.Empty(await VersionsAsync(Entity));
        Assert.False(File.Exists(Path.Combine(_dataDir, "parquet", PipelineId, Entity + ".parquet.uploading")));
    }

    // Cada tabla vuelve a la versión que tenía al procesar el snapshot; la que no ha cambiado desde
    // entonces se queda, y la que aún no existía (sin versión, o con una que ya trae datos
    // posteriores) se archiva.
    [Fact]
    public void A_restore_point_takes_each_table_to_what_it_had_at_that_snapshot()
    {
        var versions = new Dictionary<string, IReadOnlyList<ParquetVersion>>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = [Version("v2", S2, lastData: S2), Version("v1", S1, lastData: S1)],
            ["b"] = [Version("v3", S2, lastData: S1)],
            ["c"] = [Version("v4", S2, lastData: S2)],
        };
        var tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase)
        {
            ["a"] = new() { LastSnapshot = S3 },
            ["b"] = new() { LastSnapshot = S3 },
            ["c"] = new() { LastSnapshot = S3 },
            ["d"] = new() { LastSnapshot = "2026-06-01T08.00.00Z" },
            ["e"] = new() { LastSnapshot = S3 },
        };

        var atS1 = ParquetVersions.Plan(versions, tables, S1);
        Assert.Equal(["a:v1", "b:v3"], atS1.Restore.Select(r => $"{r.Entity}:{r.Version.Id}"));
        Assert.Equal(["c", "e"], atS1.Archive);

        var atS2 = ParquetVersions.Plan(versions, tables, S2);
        Assert.Equal(["a:v2", "b:v3", "c:v4"], atS2.Restore.Select(r => $"{r.Entity}:{r.Version.Id}"));
        Assert.Equal(["e"], atS2.Archive);
    }

    // Varias versiones con el mismo snapshot (un job que falló a medias y se reintentó): la vigente
    // al procesarlo es la primera que se archivó; las siguientes ya traen filas posteriores.
    [Fact]
    public void Among_versions_that_share_a_snapshot_the_oldest_is_the_one_of_that_point()
    {
        var versions = new Dictionary<string, IReadOnlyList<ParquetVersion>>
        {
            ["a"] = [Version("20261012T100000000Z", S1, jobId: "job-retry"), Version("20261011T100000000Z", S1, jobId: "job-failed")],
            ["b"] = [Version("20261013T100000000Z", S2, jobId: "job-next")],
        };

        Assert.Equal("20261011T100000000Z", ParquetVersions.VersionAt(versions["a"], S1)!.Id);
        var points = ParquetVersions.RestorePoints(versions);
        Assert.Equal([S2, S1], points.Select(p => p.Snapshot));
        Assert.Equal("job-failed", points[1].ReplacedByJobId);
    }

    // Se conservan los puntos de snapshots de la ventana y siempre el más reciente. La versión que
    // ningún punto conservado necesita se borra.
    [Fact]
    public async Task Prune_keeps_the_points_of_the_window_and_always_the_newest()
    {
        await PublishAsync(rows: 1, entity: "a");
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = SnapshotDaysAgo(20) }, Now.AddDays(-20), entity: "a");
        await PublishAsync(rows: 1, entity: "b");
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = SnapshotDaysAgo(10) }, Now.AddDays(-10), entity: "b");

        Assert.Equal(1, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 7, now: Now));
        Assert.Empty(await VersionsAsync("a"));
        Assert.Single(await VersionsAsync("b"));

        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = SnapshotDaysAgo(3) }, Now.AddDays(-3), entity: "b");
        Assert.Equal(1, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 7, now: Now));
        var kept = Assert.Single(await VersionsAsync("b"));
        Assert.Equal(SnapshotDaysAgo(3), kept.PipelineSnapshot);

        // Más allá de la ventana, pero es el único punto: se conserva.
        Assert.Equal(0, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 1, now: Now));
        Assert.Single(await VersionsAsync("b"));
    }

    // La ventana va por la fecha del snapshot, no por cuándo se archivaron sus versiones: si la poda
    // ya se llevó la versión antigua de un punto viejo y solo sobrevive una copia reciente del mismo
    // snapshot, ese punto no vuelve a ofrecerse (le faltaría la versión de entonces).
    [Fact]
    public void A_point_left_out_of_the_window_is_not_offered_again_by_a_later_copy_of_its_snapshot()
    {
        var old = SnapshotDaysAgo(20);
        var recent = SnapshotDaysAgo(2);
        var versions = new Dictionary<string, IReadOnlyList<ParquetVersion>>
        {
            ["a"] = [Version("v2", old) with { ArchivedAt = Now.AddDays(-1) }],
            ["b"] = [Version("v3", recent) with { ArchivedAt = Now.AddDays(-2) }],
        };

        Assert.Equal([recent, old], ParquetVersions.RestorePoints(versions).Select(p => p.Snapshot));
        Assert.Equal([recent], ParquetVersions.KeptPoints(versions, keepDays: 7, now: Now).Select(p => p.Snapshot));
        Assert.Empty(ParquetVersions.KeptPoints(versions, keepDays: 0, now: Now));
    }

    // Escalonado: todos los puntos de las últimas 24 h y, más atrás, el último de cada día UTC
    // dentro de la ventana. Ese último se busca entre todos los puntos del día: los de la mañana del
    // 14 no lo son porque el de las 16:00 (dentro de las 24 h) es más tardío.
    [Fact]
    public void Kept_points_are_all_of_the_last_24_hours_and_then_the_last_of_each_day()
    {
        var snapshots = new[]
        {
            "2026-10-15T11.00.00Z", "2026-10-15T07.00.00Z", "2026-10-14T16.00.00Z",
            "2026-10-14T10.00.00Z", "2026-10-14T08.00.00Z",
            "2026-10-12T22.00.00Z", "2026-10-12T15.00.00Z", "2026-10-12T03.00.00Z",
            "2026-10-09T23.00.00Z", "2026-10-09T01.00.00Z",
            "2026-10-08T10.00.00Z", "2026-10-01T23.00.00Z",
        };
        var versions = new Dictionary<string, IReadOnlyList<ParquetVersion>>
        {
            ["a"] = snapshots.Select((s, i) => Version($"v{i:00}", s)).ToList(),
        };

        Assert.Equal(
            ["2026-10-15T11.00.00Z", "2026-10-15T07.00.00Z", "2026-10-14T16.00.00Z", "2026-10-12T22.00.00Z", "2026-10-09T23.00.00Z"],
            ParquetVersions.KeptPoints(versions, keepDays: 7, now: Now).Select(p => p.Snapshot));
        Assert.Empty(ParquetVersions.KeptPoints(versions, keepDays: -1, now: Now));
    }

    // El más reciente se conserva siempre, aunque el pipeline lleve parado más que la ventana; los
    // demás puntos de su mismo día, no.
    [Fact]
    public void The_newest_point_is_always_kept_even_out_of_the_window()
    {
        var versions = new Dictionary<string, IReadOnlyList<ParquetVersion>>
        {
            ["a"] = [Version("v1", "2026-09-20T08.00.00Z"), Version("v2", "2026-09-20T20.00.00Z")],
        };

        Assert.Equal(["2026-09-20T20.00.00Z"], ParquetVersions.KeptPoints(versions, keepDays: 7, now: Now).Select(p => p.Snapshot));
    }

    // La poda borra dentro de la ventana lo que ningún punto conservado necesita, aunque todas las
    // versiones sean recientes: los puntos que no son el último de su día y la copia repetida de un
    // reintento. "b" solo cambió tras el punto 2026-10-13T08 (que cae), pero su versión es la que
    // necesita el punto 2026-10-12T20 (que queda): no se borra.
    [Fact]
    public async Task Prune_thins_the_window_to_what_the_kept_points_need()
    {
        static DateTimeOffset At(string snapshot) =>
            SnapshotFolderTime.TryParse(snapshot, out var at) ? at : throw new ArgumentException(snapshot);

        await PublishAsync(rows: 1, now: At("2026-10-12T07.00.00Z"), entity: "a");
        foreach (var snapshot in new[]
        {
            "2026-10-12T08.00.00Z", "2026-10-12T14.00.00Z", "2026-10-12T20.00.00Z",
            "2026-10-13T08.00.00Z", "2026-10-13T20.00.00Z",
            "2026-10-15T02.00.00Z", "2026-10-15T08.00.00Z",
        })
        {
            await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = snapshot }, At(snapshot).AddHours(1), entity: "a");
        }

        // Reintento que vuelve a archivar con el mismo snapshot: el punto usa la primera copia.
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = "2026-10-15T08.00.00Z" }, At("2026-10-15T10.00.00Z"), entity: "a");
        await PublishAsync(rows: 1, now: At("2026-10-12T07.00.00Z"), entity: "b");
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = "2026-10-13T08.00.00Z" }, At("2026-10-13T09.00.00Z"), entity: "b");

        Assert.Equal(4, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 7, now: Now));
        Assert.Equal(
            ["2026-10-15T08.00.00Z", "2026-10-15T02.00.00Z", "2026-10-13T20.00.00Z", "2026-10-12T20.00.00Z"],
            (await VersionsAsync("a")).Select(v => v.PipelineSnapshot));
        Assert.Equal("20261015T090000000Z", (await VersionsAsync("a"))[0].Id);
        Assert.Equal("2026-10-13T08.00.00Z", Assert.Single(await VersionsAsync("b")).PipelineSnapshot);

        // Sin nada más que podar, otra pasada no borra nada; con las versiones desactivadas, todo.
        Assert.Equal(0, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 7, now: Now));
        Assert.Equal(5, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: -1, now: Now));
        Assert.Empty(await ParquetVersions.ListAllAsync(_store, PipelineId));
    }

    // La lista de puntos puede llevar un rato abierta: restaurar un punto que la poda ya no conserva
    // (S1 no es el último de su día) se rechaza en vez de archivar las tablas sin versión de entonces.
    [Fact]
    public async Task Restoring_a_point_that_is_no_longer_kept_is_rejected()
    {
        var settings = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        var (_, _, _, orchestration, _) = Orchestration(settings: settings);
        await PublishAsync(rows: 1, entity: "a");
        await PublishAsync(rows: 2, new ParquetVersion { PipelineSnapshot = S1 }, Now.AddMinutes(-2), entity: "a");
        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S2 }, Now.AddMinutes(-1), entity: "a");

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Contains("ya no se conserva", error.Message);
        Assert.Equal(3, await CountAsync("a"));
        Assert.Equal(2, (await VersionsAsync("a")).Count);
    }

    // Restaurar el último punto de un día retira sus versiones (vuelven a ser el consolidado), y el
    // punto anterior de ese día, que la poda ya dejó caer y al que le falta la versión de "a",
    // pasaría a ser el último del día. No se ofrece ni se acepta: restaurarlo archivaría "a" (su
    // versión siguiente ya trae datos posteriores) en vez de devolverla. P1 sigue en la lista solo
    // porque P0 necesita la versión de "b" con su snapshot.
    [Fact]
    public async Task A_point_dropped_by_the_tiers_is_not_offered_again_after_restoring_the_last_of_its_day()
    {
        const string p0 = "2026-07-01T20.00.00Z", p1 = "2026-07-02T08.00.00Z", p2 = "2026-07-02T20.00.00Z", current = "2026-07-05T08.00.00Z";
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"parquetVersionDays\": 3650}");
        var settings = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        var (jobs, _, stateStore, orchestration, _) = Orchestration(settings: settings);
        var at = (long rows, string snapshot) => new ParquetVersion { Table = new TableState { RowCount = rows, LastSnapshot = snapshot }, PipelineSnapshot = snapshot };
        await PublishAsync(rows: 1, now: Now.AddDays(-4), entity: "a");
        await PublishAsync(rows: 2, at(1, p0), Now.AddDays(-3), entity: "a");
        await PublishAsync(rows: 3, at(2, p1), Now.AddDays(-2), entity: "a");
        await PublishAsync(rows: 4, at(3, p2), Now.AddDays(-1), entity: "a");
        await PublishAsync(rows: 5, now: Now.AddDays(-4), entity: "b");
        await PublishAsync(rows: 6, at(5, p1), Now.AddDays(-2), entity: "b");
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = current,
            Tables = new()
            {
                ["a"] = new TableState { RowCount = 4, LastSnapshot = current },
                ["b"] = new TableState { RowCount = 6, LastSnapshot = p2 },
            },
        });

        // La poda deja caer P1 (no es el último de su día): se va la versión de "a" con su snapshot.
        Assert.Equal(1, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 3650, now: Now));
        var job = (await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, p2))!;
        Assert.Equal(3, await CountAsync("a"));
        jobs.Update(job.Id, jobs.Get(job.Id)! with { Status = JobStatus.Ok });
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with { PendingReload = [] });

        // P2 ya no tiene versiones, pero sigue contando: P1 no se ofrece ni la poda lo recupera.
        var retired = stateStore.GetOrCreate(PipelineId).RetiredSnapshots;
        Assert.Equal([p2], retired);
        var versions = await ParquetVersions.ListAllAsync(_store, PipelineId);
        Assert.Contains(p1, ParquetVersions.RestorePoints(versions).Select(p => p.Snapshot));
        Assert.Equal([current, p0], ParquetVersions.KeptPoints(versions, 3650, Now, retired).Select(p => p.Snapshot));

        var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, p1));
        Assert.Contains("ya no se conserva", error.Message);
        Assert.Equal(3, await CountAsync("a"));
        Assert.Equal(p2, stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    [Fact]
    public async Task Prune_with_versions_disabled_removes_them_all()
    {
        await PublishAsync(rows: 1);
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = S1 }, Now.AddMinutes(-2));
        await PublishAsync(rows: 1, new ParquetVersion { PipelineSnapshot = S2 }, Now.AddMinutes(-1));

        Assert.Equal(2, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 0, now: Now));
        Assert.Empty(await VersionsAsync(Entity));
        Assert.True(await _store.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity)));
    }

    // "a" cambió después de S1 y vuelve a su copia de entonces; "b" no cambió y se queda; "c" aún
    // no existía y se archiva. Solo "a" se recarga en SQL. El punto más reciente lo deshace.
    [Fact]
    public async Task Restoring_a_point_takes_every_table_back_rewinds_the_pipeline_and_reloads_only_what_went_back()
    {
        var (jobs, tasks, stateStore, orchestration, _) = Orchestration();
        await PublishAsync(rows: 2, entity: "a");
        await PublishAsync(rows: 5, entity: "b");
        await PublishAsync(rows: 3, new ParquetVersion
        {
            ReplacedByJobId = "job-2",
            Table = new TableState { RowCount = 2, LastSnapshot = S1 },
            PipelineSnapshot = S1,
        }, entity: "a");
        await PublishAsync(rows: 4, entity: "c");
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S2,
            Tables = new()
            {
                ["a"] = new TableState { RowCount = 3, LastSnapshot = S2 },
                ["b"] = new TableState { RowCount = 5, LastSnapshot = S1 },
                ["c"] = new TableState { RowCount = 4, LastSnapshot = S2 },
            },
        });

        var job = (await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1))!;

        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        Assert.False(await _store.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "c")));
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(S1, state.LastProcessedSnapshot);
        Assert.Equal(2, state.Tables["a"].RowCount);
        Assert.Equal(5, state.Tables["b"].RowCount);
        Assert.False(state.Tables.ContainsKey("c"));
        Assert.Equal(JobType.ResyncTable, job.Type);
        var task = await tasks.GetAsync($"task-{job.Id}-sql", PipelineStage.Sql);
        Assert.Equal(ResyncMode.Reload.ToString(), task!.Payload["resyncMode"]?.ToString());
        var manifest = new IngestManifestStore(Options.Create(new AppOptions { DataDir = _dataDir })).Load(PipelineId, job.Id);
        Assert.Equal(["a"], manifest!.Entities.Select(e => e.Entity));
        Assert.Contains(jobs.Get(job.Id)!.Events, e => e.Message.Contains("Restaurado el punto del snapshot", StringComparison.Ordinal));
        Assert.Equal(["a"], state.PendingReload);

        // El re-sync termina: su recarga de SQL vacía la lista de pendientes (SqlExecutor).
        jobs.Update(job.Id, jobs.Get(job.Id)! with { Status = JobStatus.Ok });
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with { PendingReload = [] });

        // Volver a pedir el mismo punto no toca nada: "a" ya tiene su copia de entonces (su versión
        // siguiente trae datos posteriores, pero no por eso se archiva) y "c" ya está archivada.
        var again = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Contains("ya está en el punto", again.Message);
        Assert.Equal(2, await CountAsync("a"));

        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S2);

        Assert.Equal(3, await CountAsync("a"));
        Assert.Equal(4, await CountAsync("c"));
        // Cada restauración queda una vez en el registro, con el punto como objetivo; el re-sync que
        // encola no deja otra entrada.
        Assert.Equal(
            [("pipeline.restore", AuditOutcome.Ok, S1), ("pipeline.restore", AuditOutcome.Rejected, S1), ("pipeline.restore", AuditOutcome.Ok, S2)],
            _audit.Entries.Select(e => (e.Action, e.Outcome, e.Target)));
        Assert.Equal(job.Id, _audit.Entries[0].JobId);
        Assert.All(_audit.Entries, e => Assert.Equal(AuditActor.Ui(), e.Actor));
        state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(S2, state.LastProcessedSnapshot);
        Assert.Equal(4, state.Tables["c"].RowCount);
    }

    // Una tabla en pausa que se saltó S2 vuelve a S1 con el resto: su marca de backfill se quita, para
    // que el siguiente ingest la marque en el primer snapshot que se salte tras el restore. La que se
    // saltó desde S1 (el punto mismo, que sigue procesado) la conserva.
    [Fact]
    public async Task Restoring_a_point_drops_the_backfill_marks_after_it_and_keeps_the_rest()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishTwoChangedTablesAsync(stateStore);
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with
        {
            PendingBackfill = new(StringComparer.OrdinalIgnoreCase) { ["late"] = S2, ["early"] = S1 },
        });

        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var backfill = stateStore.GetOrCreate(PipelineId).PendingBackfill;
        Assert.Equal(S1, Assert.Single(backfill, e => e.Key == "early").Value);
        Assert.DoesNotContain("late", backfill.Keys);
    }

    // El restore falla a medias y el reintento del mismo punto lo termina: las marcas quedan igual.
    [Fact]
    public async Task A_retried_restore_also_drops_the_backfill_marks_after_the_point()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 2);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with
        {
            PendingBackfill = new(StringComparer.OrdinalIgnoreCase) { ["late"] = S2, ["early"] = S1 },
        });

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Equal(["early"], stateStore.GetOrCreate(PipelineId).PendingBackfill.Keys);
        Assert.NotNull(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Null(state.RestoreInProgress);
        Assert.Equal(S1, Assert.Single(state.PendingBackfill, e => e.Key == "early").Value);
        Assert.DoesNotContain("late", state.PendingBackfill.Keys);
    }

    // Las versiones que vuelven guardan la marca de backfill que su tabla tenía al archivarse. Se repone
    // la igual o anterior al punto ("a", que sustituye a su marca viva posterior, y "c"); la posterior
    // ("b") no, esos snapshots se vuelven a procesar. La marca viva anterior de "c" no se sustituye.
    [Fact]
    public async Task Restoring_a_point_puts_back_the_backfill_marks_of_the_versions_up_to_it()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishVersionsWithBackfillMarksAsync(stateStore);

        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.Equal(
            [("a", S1), ("c", S0)],
            stateStore.GetOrCreate(PipelineId).PendingBackfill.Select(e => (e.Key, e.Value)).OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    // Falla al mover "b": "a" ya volvió y su sidecar (con la marca) ya no existe. Las marcas se guardan
    // en el estado rebobinado antes de mover nada, así que el fallo no las pierde y el reintento las deja.
    [Fact]
    public async Task A_retried_restore_also_puts_back_the_backfill_marks_of_the_versions_up_to_the_point()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 2);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishVersionsWithBackfillMarksAsync(stateStore);
        (string, string)[] expected = [("a", S1), ("c", S0)];

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Equal(expected, stateStore.GetOrCreate(PipelineId).PendingBackfill.Select(e => (e.Key, e.Value)).OrderBy(e => e.Key, StringComparer.Ordinal));
        Assert.NotNull(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Null(state.RestoreInProgress);
        Assert.Equal(expected, state.PendingBackfill.Select(e => (e.Key, e.Value)).OrderBy(e => e.Key, StringComparer.Ordinal));
    }

    // Un sidecar de antes de guardar la marca no la trae: la tabla vuelve igual y no se repone nada.
    [Fact]
    public async Task A_version_archived_without_a_backfill_mark_restores_as_before()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishAsync(rows: 2, entity: "a");
        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S1 }, entity: "a");
        var id = Assert.Single(await VersionsAsync("a")).Id;
        File.WriteAllText(
            Path.Combine(_dataDir, "parquet", ParquetVersions.Root, PipelineId, "a", id + ".json"),
            $$"""{"id":"{{id}}","archivedAt":"2026-10-15T12:00:00+00:00","table":{"rowCount":2,"lastSnapshot":"{{S0}}","status":"ok"},"pipelineSnapshot":"{{S1}}","schemaJson":"{\"rows\":2}"}""");
        File.Delete(IndexFile(PipelineId));
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S2,
            Tables = new() { ["a"] = new TableState { RowCount = 3, LastSnapshot = S2 } },
            PendingBackfill = new(StringComparer.OrdinalIgnoreCase) { ["early"] = S1 },
        });

        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.Equal(2, await CountAsync("a"));
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(S0, state.Tables["a"].LastSnapshot);
        Assert.Equal([("early", S1)], state.PendingBackfill.Select(e => (e.Key, e.Value)));
    }

    // Con el pipeline en S3, "a" y "c" (nacida después de S1) están en pausa desde S3. Restaurar S1 les
    // quita la marca, así que la copia que archiva cada una (al volver "a" a su versión y al archivar
    // "c") la lleva: el punto S3 la devuelve con lo que se saltó. "b" no tenía marca y su copia tampoco.
    [Fact]
    public async Task Restoring_a_point_archives_each_table_with_the_backfill_mark_it_had_before_rewinding()
    {
        var (_, _, stateStore, orchestration, artifacts) = Orchestration();
        await PublishTwoChangedTablesAsync(stateStore, newTable: "c");
        MarkPausedAtS3(stateStore, "a", "c");

        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["a"]).PendingBackfill);
        Assert.Null(Assert.Single(versions["b"]).PendingBackfill);
        Assert.Equal(S3, Assert.Single(versions["c"]).PendingBackfill);
        Assert.Empty(stateStore.GetOrCreate(PipelineId).PendingBackfill);
    }

    // Falla al mover "a": el estado guardado ya está rebobinado y sin marcas. El reintento termina "a"
    // (la que estaba a medias) y mueve "b" (que el primer intento no llegó a tocar): las dos copias
    // llevan la marca de antes del restore, la que guardó el primer intento.
    [Fact]
    public async Task A_retried_restore_archives_with_the_backfill_marks_from_before_rewinding()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 1);
        var (_, _, stateStore, orchestration, artifacts) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        MarkPausedAtS3(stateStore, "a", "b");

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Empty(stateStore.GetOrCreate(PipelineId).PendingBackfill);
        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["a"]).PendingBackfill);
        Assert.Equal(S3, Assert.Single(versions["b"]).PendingBackfill);
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
    }

    // Falla al archivar "c", nacida después de S1 y en pausa: el reintento la archiva con su marca de
    // antes del restore, no con el estado ya rebobinado que la perdió.
    [Fact]
    public async Task A_restore_retried_after_failing_to_archive_archives_with_the_backfill_mark_from_before_rewinding()
    {
        var failing = new FailingOnceArtifacts(failArchiveAt: 1);
        var (_, _, stateStore, orchestration, artifacts) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore, newTable: "c");
        MarkPausedAtS3(stateStore, "c");

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["c"]).PendingBackfill);
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
    }

    // Un restore a medias guardado por una versión anterior no trae las marcas de antes de rebobinar:
    // el reintento lo termina como antes, con las del estado guardado (ya sin ellas).
    [Fact]
    public async Task A_half_done_restore_saved_without_the_marks_from_before_rewinding_is_retried_as_before()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 1);
        var (_, _, stateStore, orchestration, artifacts) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        MarkPausedAtS3(stateStore, "a", "b");
        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        var stateFile = Path.Combine(_dataDir, PipelineId, "state", "pipeline_state.json");
        var saved = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(stateFile))!;
        var inProgress = saved["restoreInProgress"]!.AsObject();
        Assert.True(inProgress.Remove("fromPendingBackfill"));
        File.WriteAllText(stateFile, saved.ToJsonString());

        Assert.NotNull(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["a"]).PipelineSnapshot);
        Assert.Null(Assert.Single(versions["a"]).PendingBackfill);
        Assert.Null(Assert.Single(versions["b"]).PendingBackfill);
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Null(state.RestoreInProgress);
        Assert.Empty(state.PendingRestore);
        Assert.Empty(state.PendingBackfill);
    }

    // Un reintento tras fallar en el bucle de archivado: las tablas ya volvieron atrás y solo queda
    // archivar las que aún no existían. Se archivan con el snapshot de sus datos (no con el ya
    // rebobinado) y no hay nada que recargar en SQL.
    [Fact]
    public async Task A_retry_that_only_has_tables_to_archive_archives_them_without_a_reload()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishAsync(rows: 2, entity: "a");
        await PublishAsync(rows: 4, entity: "c");
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S1,
            Tables = new()
            {
                ["a"] = new TableState { RowCount = 2, LastSnapshot = S1 },
                ["c"] = new TableState { RowCount = 4, LastSnapshot = S2 },
            },
        });

        Assert.Null(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Equal(2, await CountAsync("a"));
        Assert.False(await _store.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "c")));
        Assert.Equal(S2, Assert.Single(await VersionsAsync("c")).PipelineSnapshot);
        Assert.False(stateStore.GetOrCreate(PipelineId).Tables.ContainsKey("c"));
    }

    // Falla al restaurar la segunda tabla: la primera ya volvió atrás y su versión de entonces se
    // consumió, así que el reintento no la ve en el plan. Si solo recargara lo que restaura él, SQL
    // se quedaría con los datos posteriores de esa tabla mientras el parquet vuelve al punto.
    [Fact]
    public async Task A_restore_that_fails_halfway_reloads_on_retry_the_tables_it_had_already_moved()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 2);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.NotNull(job);
        Assert.Equal([AuditOutcome.Error, AuditOutcome.Ok], _audit.Entries.Select(e => e.Outcome));
        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        Assert.Equal(["a", "b"], ReloadedEntities(job!).Order(StringComparer.Ordinal));
    }

    // El proceso cae tras mover la primera tabla a su versión de entonces y antes de guardar su
    // estado. Esa versión ya se consumió y el estado aún dice que la tabla trae datos posteriores: un
    // plan recalculado archivaría el consolidado correcto y la sacaría de la recarga. El reintento la
    // termina desde la marca que dejó el primer intento.
    [Fact]
    public async Task A_restore_that_crashes_after_moving_a_table_finishes_it_on_retry()
    {
        var failing = new FailingOnceArtifacts(failAfterRestoreAt: 1);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.True(await _store.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "a")));
        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(5, await CountAsync("b"));
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(2, state.Tables["a"].RowCount);
        Assert.Equal(5, state.Tables["b"].RowCount);
        Assert.Empty(state.PendingRestore);
        Assert.Equal(["a", "b"], ReloadedEntities(job!).Order(StringComparer.Ordinal));
    }

    // El pipeline está en S3 y las tablas cambiaron por última vez en S2. El restore a S1 falla al
    // mover "a" y el reintento la termina desde su marca y planifica "b" de nuevo: las dos copias
    // archivadas llevan la etiqueta S3, la del pipeline antes del restore, no la del estado rebobinado.
    // Así el punto S3 sigue deshaciendo el restore.
    [Fact]
    public async Task A_retried_restore_labels_the_archived_copies_with_the_snapshot_from_before_the_restore()
    {
        var failing = new FailingOnceArtifacts(failRestoreAt: 1);
        var (_, _, stateStore, orchestration, artifacts) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with { LastProcessedSnapshot = S3 });

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["a"]).PipelineSnapshot);
        Assert.Equal(S3, Assert.Single(versions["b"]).PipelineSnapshot);
    }

    // El restore a S1 ya movió "a" y "b" y borró sus marcas, y falla al archivar "c". El reintento no
    // tiene marcas de las que sacar el snapshot de antes del restore: lo toma del restore en curso, así
    // que "c" se archiva con la etiqueta S3 y el punto S3 la recupera.
    [Fact]
    public async Task A_restore_retried_after_failing_to_archive_labels_the_archive_with_the_snapshot_from_before_the_restore()
    {
        var failing = new FailingOnceArtifacts(failArchiveAt: 1);
        var (_, _, stateStore, orchestration, artifacts) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore, newTable: "c");
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with { LastProcessedSnapshot = S3 });

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Empty(stateStore.GetOrCreate(PipelineId).PendingRestore);
        await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        var versions = await artifacts.ListAllVersionsAsync(PipelineId);
        Assert.Equal(S3, Assert.Single(versions["c"]).PipelineSnapshot);
        Assert.Equal(S3, Assert.Single(versions["a"]).PipelineSnapshot);
        Assert.Equal(S3, Assert.Single(versions["b"]).PipelineSnapshot);
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
    }

    // Un restore a medias solo se termina con su mismo punto: con otro, las tablas ya movidas se
    // archivarían con la etiqueta de ese otro punto y su contenido del primero dejaría de poder elegirse.
    // Se rechaza sin tocar nada y el mismo punto lo sigue terminando.
    [Fact]
    public async Task A_half_done_restore_is_only_finished_by_the_same_point()
    {
        var failing = new FailingOnceArtifacts(failAfterRestoreAt: 1);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        var halfDone = stateStore.GetOrCreate(PipelineId);

        var other = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S2));

        Assert.Contains($"El restore al punto {S1} quedó a medias", other.Message);
        var state = stateStore.GetOrCreate(PipelineId);
        Assert.Equal(S1, state.RestoreInProgress?.Snapshot);
        Assert.Equal(halfDone.PendingRestore.Keys, state.PendingRestore.Keys);
        Assert.Equal(halfDone.Tables["b"].RowCount, state.Tables["b"].RowCount);

        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);
        Assert.Equal(["a", "b"], ReloadedEntities(job!).Order(StringComparer.Ordinal));
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
    }

    // El restore cayó después de mover y archivar todo pero antes de cerrarse: al reintentarlo no le
    // queda nada que hacer. Antes respondía "ya está en el punto" (un error) aunque lo dejaba cerrado;
    // ahora lo cierra y termina bien.
    [Fact]
    public async Task Finishing_a_half_done_restore_with_nothing_left_succeeds_and_clears_it()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishAsync(rows: 2, entity: "a");
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S1,
            Tables = new() { ["a"] = new TableState { RowCount = 2, LastSnapshot = S1 } },
            RestoreInProgress = new() { Snapshot = S1, FromSnapshot = S2 },
        });

        Assert.Null(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
        Assert.Equal(AuditOutcome.Ok, Assert.Single(_audit.Entries).Outcome);
    }

    // Con un restore a medias ningún job arranca: una ingesta escribiría el estado de una tabla
    // marcada y terminar después la marca lo pisaría. Al reintentar el restore se vuelve a permitir.
    [Fact]
    public async Task A_run_is_rejected_while_a_restore_is_half_done_and_allowed_after_the_retry()
    {
        var failing = new FailingOnceArtifacts(failAfterRestoreAt: 1);
        var (jobs, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore);
        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        var rejected = await Assert.ThrowsAsync<RestorePendingException>(() => orchestration.RunPipelineAsync(AuditActor.Ui(), PipelineId, JobType.Incremental));
        Assert.Contains("restore a medias", rejected.Message);

        var restoreJob = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);
        jobs.Update(restoreJob!.Id, jobs.Get(restoreJob.Id)! with { Status = JobStatus.Ok });

        var run = await orchestration.RunPipelineAsync(AuditActor.Ui(), PipelineId, JobType.Incremental);
        Assert.Equal(JobType.Incremental, run.Type);
    }

    // Falla al archivar, con las tablas movidas y sus marcas ya borradas: el restore sigue a medias y
    // ningún job arranca, porque una ingesta avanzaría el pipeline y el reintento etiquetaría lo que
    // archiva con un snapshot viejo. Al reintentar el restore termina y se vuelve a permitir.
    [Fact]
    public async Task A_run_is_rejected_after_a_restore_fails_to_archive_and_allowed_after_the_retry()
    {
        var failing = new FailingOnceArtifacts(failArchiveAt: 1);
        var (jobs, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore, newTable: "c");
        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Empty(stateStore.GetOrCreate(PipelineId).PendingRestore);

        var rejected = await Assert.ThrowsAsync<RestorePendingException>(() => orchestration.RunPipelineAsync(AuditActor.Ui(), PipelineId, JobType.Incremental));
        Assert.Contains("restore a medias", rejected.Message);

        var restoreJob = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
        jobs.Update(restoreJob!.Id, jobs.Get(restoreJob.Id)! with { Status = JobStatus.Ok });

        var run = await orchestration.RunPipelineAsync(AuditActor.Ui(), PipelineId, JobType.Incremental);
        Assert.Equal(JobType.Incremental, run.Type);
    }

    // Falla en el bucle de archivado: lo restaurado ya está en su sitio y al reintento solo le queda
    // archivar. Aun así debe recargar en SQL lo que volvió atrás en el primer intento.
    [Fact]
    public async Task A_retry_after_failing_to_archive_still_reloads_what_went_back()
    {
        var failing = new FailingOnceArtifacts(failArchiveAt: 1);
        var (_, _, stateStore, orchestration, _) = Orchestration(failing.Wrap);
        await PublishTwoChangedTablesAsync(stateStore, newTable: "c");

        await Assert.ThrowsAsync<IOException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.NotNull(job);
        Assert.False(await _store.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "c")));
        Assert.Equal(["a", "b"], ReloadedEntities(job!).Order(StringComparer.Ordinal));
    }

    // Una tabla pendiente de un restore anterior que el punto elegido archiva (aún no existía): ya no
    // tiene consolidado que recargar, así que sale de la lista y no va al re-sync.
    [Fact]
    public async Task A_pending_table_that_the_point_archives_is_not_reloaded()
    {
        var (_, _, stateStore, orchestration, _) = Orchestration();
        await PublishTwoChangedTablesAsync(stateStore, newTable: "x");
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with { PendingReload = ["x"] });

        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.Equal(["a", "b"], ReloadedEntities(job!).Order(StringComparer.Ordinal));
        Assert.Equal(["a", "b"], stateStore.GetOrCreate(PipelineId).PendingReload.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Restoring_is_refused_while_a_job_runs_on_the_pipeline()
    {
        var (jobs, _, _, orchestration, _) = Orchestration();
        await PublishAsync(rows: 2);
        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S1 });
        jobs.Create(new Job { Id = "job-running", PipelineId = PipelineId, Status = JobStatus.Running });

        await Assert.ThrowsAsync<PipelineBusyException>(() => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Equal(3, await CountAsync(Entity));
    }

    [Fact]
    public async Task Deleting_the_versions_of_a_pipeline_leaves_other_pipelines_alone()
    {
        var (_, _, _, _, artifacts) = Orchestration();
        await PublishAsync(rows: 1);
        await PublishAsync(rows: 1);
        await PublishAsync(rows: 1, pipelineId: "pipe-other");
        await PublishAsync(rows: 1, pipelineId: "pipe-other");
        await VersionsAsync(Entity);
        await VersionsAsync(Entity, "pipe-other");
        Assert.True(File.Exists(IndexFile(PipelineId)));

        Assert.Equal(1, await artifacts.DeleteVersionsAsync(PipelineId));

        Assert.False(File.Exists(IndexFile(PipelineId)));
        Assert.True(File.Exists(IndexFile("pipe-other")));
        Assert.Empty(await VersionsAsync(Entity));
        Assert.Single(await VersionsAsync(Entity, "pipe-other"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dataDir, "parquet", ParquetVersions.Root, PipelineId), "*", SearchOption.AllDirectories));
    }

    // Con las versiones desactivadas cada ingesta borra todas; en un pipeline que nunca archivó nada
    // no hay _versions/ (ni índice que borrar) y no debe fallar.
    [Fact]
    public async Task Prune_with_versions_disabled_on_a_pipeline_without_versions_does_nothing()
    {
        Assert.Equal(0, await ParquetVersions.PruneAsync(_store, PipelineId, keepDays: 0, now: Now));
        Assert.False(Directory.Exists(Path.Combine(_dataDir, "parquet", ParquetVersions.Root)));
    }

    // El índice evita leer en cada listado el sidecar (con su schema) de todas las versiones: solo se
    // leen los de las versiones nuevas, y las que se sacan de la lista desaparecen de él.
    [Fact]
    public async Task Listing_the_versions_reads_each_sidecar_only_once()
    {
        var store = new CountingStore(_store);
        await PublishAsync(rows: 1, entity: "a");
        await PublishAsync(rows: 2, new ParquetVersion { PipelineSnapshot = S1, ReplacedByJobId = "job-1", Table = new TableState { RowCount = 1, LastSnapshot = S1 } }, Now.AddMinutes(-3), entity: "a");
        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S2 }, Now.AddMinutes(-2), entity: "a");
        await PublishAsync(rows: 1, entity: "b");
        await PublishAsync(rows: 2, new ParquetVersion { PipelineSnapshot = S2 }, Now.AddMinutes(-1), entity: "b");

        var first = await ParquetVersions.ListAllAsync(store, PipelineId);
        Assert.Equal(3, store.SidecarReads);

        var second = await ParquetVersions.ListAllAsync(store, PipelineId);
        Assert.Equal(3, store.SidecarReads);
        Assert.Equal(Describe(first), Describe(second));
        var fromIndex = second["a"].Single(v => v.PipelineSnapshot == S1);
        Assert.Equal("job-1", fromIndex.ReplacedByJobId);
        Assert.Equal(1, fromIndex.Table!.RowCount);

        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S3 }, Now, entity: "b");
        await _store.DeleteParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "a"));
        await ParquetVersions.TakeAsync(store, PipelineId, "a", fromIndex.Id);
        var third = await ParquetVersions.ListAllAsync(store, PipelineId);
        Assert.Equal(4, store.SidecarReads);
        Assert.Equal([S2], third["a"].Select(v => v.PipelineSnapshot));
        Assert.Equal([S3, S2], third["b"].Select(v => v.PipelineSnapshot));

        await ParquetVersions.ListAllAsync(store, PipelineId);
        Assert.Equal(4, store.SidecarReads);
    }

    // El índice es una caché: si falta o está corrupto se reconstruye desde los sidecars.
    [Fact]
    public async Task A_missing_or_corrupt_index_is_rebuilt_from_the_sidecars()
    {
        await PublishAsync(rows: 1);
        await PublishAsync(rows: 2, new ParquetVersion { PipelineSnapshot = S1 }, Now.AddMinutes(-1));
        await PublishAsync(rows: 3, new ParquetVersion { PipelineSnapshot = S2 });
        var expected = Describe(await ParquetVersions.ListAllAsync(_store, PipelineId));

        File.WriteAllText(IndexFile(PipelineId), "{ no es json");
        Assert.Equal(expected, Describe(await ParquetVersions.ListAllAsync(_store, PipelineId)));

        File.Delete(IndexFile(PipelineId));
        Assert.Equal(expected, Describe(await ParquetVersions.ListAllAsync(_store, PipelineId)));
        Assert.True(File.Exists(IndexFile(PipelineId)));
    }

    // NeededBy es VersionAt de cada punto en una sola pasada: con versiones que comparten snapshot,
    // sin snapshot y puntos sin versión posterior, elige exactamente las mismas.
    [Fact]
    public void The_versions_needed_by_the_kept_points_are_those_of_VersionAt()
    {
        var random = new Random(42);
        var snapshots = Enumerable.Range(0, 12).Select(i => $"2026-07-{i + 1:00}T08.00.00Z").ToList();
        for (var round = 0; round < 200; round++)
        {
            var versions = Enumerable.Range(0, random.Next(0, 15))
                .Select(i => new ParquetVersion
                {
                    Id = $"20261001T{random.Next(0, 24):00}{i:0000}000Z",
                    PipelineSnapshot = random.Next(0, 6) == 0 ? null : snapshots[random.Next(snapshots.Count)],
                })
                .ToList();
            var points = snapshots.Where(_ => random.Next(0, 3) == 0)
                .Select(s => new RestorePoint(s, Now, null))
                .ToList();

            var expected = points.Select(p => ParquetVersions.VersionAt(versions, p.Snapshot)?.Id).OfType<string>().ToHashSet();

            Assert.Equal(expected.Order(), ParquetVersions.NeededBy(versions, points).Order());
        }
    }

    // Sin la clave en settings.json (instalaciones previas) las versiones quedan activas, no a 0.
    [Fact]
    public void Settings_without_the_key_keep_seven_days_of_versions()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"schedulerPollMinutes\": 5}");

        var settings = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir })).Get();

        Assert.Equal(7, settings.ParquetVersionDays);
    }

    private async Task PublishAsync(int rows, ParquetVersion? archiveAs = null, DateTimeOffset? now = null, string pipelineId = PipelineId, string entity = Entity)
    {
        var local = await LocalParquetAsync(rows);
        await ParquetVersions.PublishAsync(
            _store, pipelineId, entity, local, rows, $"{{\"rows\":{rows}}}", archiveAs ?? new ParquetVersion(), now ?? Now);
    }

    // Versiones de una tabla, la más reciente primero, como las ven la página y la poda.
    private async Task<IReadOnlyList<ParquetVersion>> VersionsAsync(string entity, string pipelineId = PipelineId) =>
        (await ParquetVersions.ListAllAsync(_store, pipelineId)).GetValueOrDefault(entity) ?? [];

    private string IndexFile(string pipelineId) => Path.Combine(_dataDir, "parquet", ParquetVersions.Root, pipelineId + ".index.json");

    private static IEnumerable<string> Describe(IReadOnlyDictionary<string, IReadOnlyList<ParquetVersion>> versions) =>
        versions.OrderBy(e => e.Key, StringComparer.Ordinal)
            .SelectMany(e => e.Value.Select(v => $"{e.Key}/{v.Id} {v.ArchivedAt:O} {v.PipelineSnapshot} {v.ReplacedByJobId} {v.Table?.RowCount} {v.Table?.LastSnapshot}"));

    private static string SnapshotDaysAgo(int days) =>
        Now.AddDays(-days).UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private Task<long> CountAsync(string entity) =>
        _store.CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, entity));

    private static ParquetVersion Version(string id, string pipelineSnapshot, string? lastData = null, string? jobId = null) => new()
    {
        Id = id,
        PipelineSnapshot = pipelineSnapshot,
        ReplacedByJobId = jobId,
        Table = lastData is null ? null : new TableState { LastSnapshot = lastData },
    };

    private async Task<string> LocalParquetAsync(int rows)
    {
        var path = Path.Combine(_dataDir, "staging", Guid.NewGuid().ToString("N") + ".parquet");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var file = File.Create(path);
        await ParquetMaterializer.WriteToStreamAsync(file, Schema, Enumerable.Range(0, rows)
            .Select(_ => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = Now })
            .ToList());
        return path;
    }

    private (JobService Jobs, TaskStore Tasks, PipelineStateStore State, OrchestrationService Orchestration, ParquetArtifactService Artifacts) Orchestration(
        Func<IParquetArtifactService, IParquetArtifactService>? wrapArtifacts = null, SettingsStore? settings = null)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var jobs = new JobService(new JobStore(options));
        var tasks = new TaskStore(options, new SettingsStore(options));
        var stateStore = new PipelineStateStore(options);
        var pipelines = new SinglePipelineService(PipelineId);
        var artifacts = new ParquetArtifactService(pipelines, new StoreFactory(_store), _audit, options, jobs, tasks);
        var orchestration = new OrchestrationService(
            options, pipelines, jobs, tasks, new WorkerRegistry(options), new IngestManifestStore(options),
            new ReportStore(options), wrapArtifacts?.Invoke(artifacts) ?? artifacts, _audit, stateStore, settings: settings);
        return (jobs, tasks, stateStore, orchestration, artifacts);
    }

    // "a" y "b" cambiaron desde S1 (2→3 y 5→6 filas); newTable, si se da, nació después de S1.
    private async Task PublishTwoChangedTablesAsync(PipelineStateStore stateStore, string? newTable = null)
    {
        var atS1 = (int rows) => new ParquetVersion { Table = new TableState { RowCount = rows, LastSnapshot = S1 }, PipelineSnapshot = S1 };
        await PublishAsync(rows: 2, entity: "a");
        await PublishAsync(rows: 3, atS1(2), entity: "a");
        await PublishAsync(rows: 5, entity: "b");
        await PublishAsync(rows: 6, atS1(5), entity: "b");
        var tables = new Dictionary<string, TableState>
        {
            ["a"] = new() { RowCount = 3, LastSnapshot = S2 },
            ["b"] = new() { RowCount = 6, LastSnapshot = S2 },
        };
        if (newTable is not null)
        {
            await PublishAsync(rows: 4, entity: newTable);
            tables[newTable] = new() { RowCount = 4, LastSnapshot = S2 };
        }

        stateStore.Save(new PipelineState { PipelineId = PipelineId, LastProcessedSnapshot = S2, Tables = tables });
    }

    // Tres tablas con datos hasta S0 que se saltaron snapshots en pausa y luego se reescribieron, con
    // el pipeline en S3. "a" y "c" se archivaron en S1 con la marca S1; "b" en S2 con la marca S2. Ahora
    // "a" vuelve a estar en pausa desde S2 y "c" tiene una marca viva anterior, S0.
    private async Task PublishVersionsWithBackfillMarksAsync(PipelineStateStore stateStore)
    {
        var archived = (string snapshot) => new ParquetVersion
        {
            Table = new TableState { RowCount = 2, LastSnapshot = S0 },
            PipelineSnapshot = snapshot,
            PendingBackfill = snapshot,
        };
        foreach (var (entity, snapshot) in new[] { ("a", S1), ("b", S2), ("c", S1) })
        {
            await PublishAsync(rows: 2, entity: entity);
            await PublishAsync(rows: 3, archived(snapshot), entity: entity);
        }

        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = S3,
            Tables = new()
            {
                ["a"] = new TableState { RowCount = 3, LastSnapshot = S3 },
                ["b"] = new TableState { RowCount = 3, LastSnapshot = S3 },
                ["c"] = new TableState { RowCount = 3, LastSnapshot = S3 },
            },
            PendingBackfill = new(StringComparer.OrdinalIgnoreCase) { ["a"] = S2, ["c"] = S0 },
        });
    }

    // Pipeline en S3 con las tablas dadas en pausa desde S3 (su primer snapshot saltado).
    private static void MarkPausedAtS3(PipelineStateStore stateStore, params string[] entities) =>
        stateStore.Save(stateStore.GetOrCreate(PipelineId) with
        {
            LastProcessedSnapshot = S3,
            PendingBackfill = entities.ToDictionary(e => e, _ => S3, StringComparer.OrdinalIgnoreCase),
        });

    private IEnumerable<string> ReloadedEntities(Job job) =>
        new IngestManifestStore(Options.Create(new AppOptions { DataDir = _dataDir })).Load(PipelineId, job.Id)!.Entities.Select(e => e.Entity);

    // Falla una sola vez en la N-ésima restauración o archivado, como un error de IO a mitad del restore.
    // failAfterRestoreAt: la N-ésima restauración se hace y luego falla, como una caída del proceso
    // justo después de mover el fichero.
    private sealed class FailingOnceArtifacts(int failRestoreAt = 0, int failArchiveAt = 0, int failAfterRestoreAt = 0)
    {
        private readonly int _failRestoreAt = failRestoreAt;
        private readonly int _failArchiveAt = failArchiveAt;
        private readonly int _failAfterRestoreAt = failAfterRestoreAt;
        private int _restores;
        private int _archives;

        public IParquetArtifactService Wrap(IParquetArtifactService inner) => new Artifacts(inner, this);

        private sealed class Artifacts(IParquetArtifactService inner, FailingOnceArtifacts owner) : IParquetArtifactService
        {
            public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pipelineId, CancellationToken cancellationToken = default) =>
                inner.ListAsync(pipelineId, cancellationToken);

            public Task<Stream?> OpenAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
                inner.OpenAsync(pipelineId, blobPath, cancellationToken);

            public Task<bool> DeleteAsync(AuditActor actor, string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
                DeleteUnauditedAsync(pipelineId, blobPath, cancellationToken);

            public Task<bool> DeleteUnauditedAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
                inner.DeleteUnauditedAsync(pipelineId, blobPath, cancellationToken);

            public Task<IReadOnlyDictionary<string, IReadOnlyList<ParquetVersion>>> ListAllVersionsAsync(string pipelineId, CancellationToken cancellationToken = default) =>
                inner.ListAllVersionsAsync(pipelineId, cancellationToken);

            public async Task<ParquetVersion> RestoreVersionAsync(
                string pipelineId, string entity, string versionId, ParquetVersion archiveCurrentAs, CancellationToken cancellationToken = default)
            {
                if (++owner._restores == owner._failRestoreAt)
                {
                    throw new IOException("Fallo simulado al restaurar.");
                }

                var restored = await inner.RestoreVersionAsync(pipelineId, entity, versionId, archiveCurrentAs, cancellationToken);
                return owner._restores == owner._failAfterRestoreAt
                    ? throw new IOException("Caída simulada tras restaurar.")
                    : restored;
            }

            public Task ArchiveCurrentAsync(string pipelineId, string entity, ParquetVersion info, CancellationToken cancellationToken = default) =>
                ++owner._archives == owner._failArchiveAt
                    ? throw new IOException("Fallo simulado al archivar.")
                    : inner.ArchiveCurrentAsync(pipelineId, entity, info, cancellationToken);
        }
    }

    // Cuenta las lecturas de sidecars de versiones (no las del índice).
    private sealed class CountingStore(IParquetStore inner) : IParquetStore
    {
        private int _sidecarReads;

        // Los sidecars se leen en paralelo.
        public int SidecarReads => Volatile.Read(ref _sidecarReads);

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) =>
            inner.UploadParquetAsync(blobPath, content, cancellationToken);

        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) =>
            inner.OpenParquetReadAsync(blobPath, cancellationToken);

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) =>
            inner.ParquetExistsAsync(blobPath, cancellationToken);

        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) =>
            inner.DeleteParquetAsync(blobPath, cancellationToken);

        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) =>
            inner.ListParquetAsync(prefix, cancellationToken);

        public Task<long> CountParquetRowsAsync(string blobPath, bool excludeDeleteRows = false, CancellationToken cancellationToken = default) =>
            inner.CountParquetRowsAsync(blobPath, excludeDeleteRows, cancellationToken);

        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) =>
            inner.UploadTextAsync(blobPath, content, cancellationToken);

        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            if (blobPath.StartsWith(ParquetVersions.Prefix(PipelineId), StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _sidecarReads);
            }

            return inner.ReadTextAsync(blobPath, cancellationToken);
        }

        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) =>
            inner.MoveAsync(fromPath, toPath, cancellationToken);
    }

    private sealed class StoreFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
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
