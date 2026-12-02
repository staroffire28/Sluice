using Sluice.Portal.Tests.Fakes;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Qué parquet mergea la etapa SQL y en qué modo: el delta de la corrida (solo lo nuevo) en un
// Incremental, o el consolidado completo cuando el delta no basta para dejar SQL al día.
public sealed class SqlExecutorDeltaTests : IDisposable
{
    private const string PipelineId = "pipe-delta";
    private const string JobId = "job-delta";
    private const string Entity = "account";

    private static readonly Guid Old1 = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Old2 = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Fresh = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid Gone = Guid.Parse("44444444-4444-4444-4444-444444444444");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-sqldelta-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly IngestManifestStore _manifests;
    private readonly JobService _jobs;
    private readonly BytesParquetStore _parquet = new();

    public SqlExecutorDeltaTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, TranslateEnums = false });
        _manifests = new IngestManifestStore(_options);
        _jobs = new JobService(new JobStore(_options));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Incremental con delta y tabla con datos: solo las filas de la corrida, sin reescribir las
    // que no cambiaron; el delta se borra al terminar la etapa.
    [Fact]
    public async Task Incremental_with_delta_merges_only_the_delta_and_then_deletes_it()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 10, writeDelta: true);

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.UpsertNewer, call.Mode);
        Assert.Equal([Fresh], call.Ids);
        Assert.False(Directory.Exists(Path.GetDirectoryName(_manifests.GetDeltaPath(PipelineId, JobId, Entity))));
    }

    // Tabla destino vacía (destino nuevo o vaciada a mano): el delta no la dejaría completa.
    [Fact]
    public async Task Incremental_into_an_empty_table_loads_the_consolidated_with_a_plain_insert()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 0, writeDelta: true);

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.InsertIntoEmpty, call.Mode);
        Assert.Equal(3, call.Ids.Count);
    }

    // Force/Reload: siempre el consolidado, reescribiendo todo (p. ej. etiquetas de enums nuevas).
    [Fact]
    public async Task Force_merges_the_consolidated_unconditionally_even_if_a_delta_exists()
    {
        var merge = await RunAsync(JobType.Force, targetRows: 10, writeDelta: true);

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.Upsert, call.Mode);
        Assert.Equal(3, call.Ids.Count);
    }

    // Reload de una tabla con más filas que un lote: las claves para las huérfanas llegan a SQL
    // lote a lote, nunca todas juntas en memoria.
    [Fact]
    public async Task Reload_sends_the_source_keys_batch_by_batch()
    {
        var extra = 2 * SqlMergeExecutor.BatchSize;
        var merge = await RunAsync(JobType.Force, targetRows: 10, writeDelta: false, extraRows: extra);

        Assert.Equal(3 + extra, merge.KeyBatches.Sum());
        Assert.Equal(3, merge.KeyBatches.Count);
        Assert.All(merge.KeyBatches, size => Assert.True(size <= SqlMergeExecutor.BatchSize));
        Assert.True(merge.OrphansDeleted);
    }

    // La tabla quedó pendiente de SQL en un job anterior (PipelineState.PendingSql): sus filas pueden
    // no estar en la tabla, así que se carga el consolidado entero y no el delta.
    [Fact]
    public async Task Incremental_of_a_table_left_pending_by_an_earlier_job_uses_the_consolidated()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 10, writeDelta: true, pendingOwner: "job-prev");

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.Upsert, call.Mode);
        Assert.Equal(3, call.Ids.Count);
        Assert.Contains(_jobs.Get(JobId)!.Events, e => e.MessageKey == "Event.Sql.PendingFullMerge" && e.Message.Contains("job-prev"));
    }

    // Las sentencias corren sin límite de tiempo: si una se queda más del umbral sin avanzar (un
    // bloqueo en el destino), la línea de tiempo del job lo avisa en vez de cortarla. La sentencia
    // simulada sigue "bloqueada" hasta que aparece el aviso (como mucho 10 s): con una duración fija,
    // el temporizador del aviso podía llegar tarde con la suite en paralelo y el test fallaba.
    [Fact]
    public async Task A_statement_that_runs_past_the_threshold_is_flagged_as_a_possible_block()
    {
        await RunAsync(JobType.Force, targetRows: 10, writeDelta: false,
            mergeGate: UntilEventAsync("posible bloqueo"), stallAlertAfter: TimeSpan.FromMilliseconds(150));

        // Solo el aviso del MERGE retenido: en una máquina lenta, los pasos siguientes de la recarga
        // (huérfanas, conteo) también pueden pasar el umbral del test y avisar con razón.
        var warning = Assert.Single(_jobs.Get(JobId)!.Events,
            e => e.Message.Contains("posible bloqueo") && e.Message.Contains($"{Entity} · merge"));
        Assert.Equal(EventLevel.Warning, warning.Level);
    }

    // El delta es desechable: si no está (otro volumen, borrado), se usa el consolidado.
    [Fact]
    public async Task Incremental_whose_delta_file_is_missing_uses_the_consolidated()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 10, writeDelta: false);

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.Upsert, call.Mode);
        Assert.Equal(3, call.Ids.Count);
    }

    // DeleteMode.Delete (por defecto): la fila de borrado de F&O no se mergea; su Id se borra en SQL.
    [Fact]
    public async Task Delete_mode_skips_the_delete_row_and_deletes_its_id()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 10, writeDelta: true, deletedId: Gone);

        var call = Assert.Single(merge.Calls);
        Assert.Equal([Fresh], call.Ids);
        Assert.Equal([Gone], merge.DeletedKeys);
        Assert.Contains(_jobs.Get(JobId)!.Events, e => e.Message.Contains("borrada(s) en F&O"));
    }

    // DeleteMode.Ignore: la fila de borrado se mergea como cualquier otra y no se borra nada.
    [Fact]
    public async Task Ignore_mode_merges_the_delete_row_like_any_other()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 10, writeDelta: true, deletedId: Gone, deleteMode: DeleteMode.Ignore);

        var call = Assert.Single(merge.Calls);
        Assert.Equal([Fresh, Gone], call.Ids);
        Assert.Empty(merge.DeletedKeys);
    }

    // Force no pasa por el ingest (que fija el conteo de Tablas): tras la recarga el conteo se toma
    // de SQL. Un Incremental no lo toca.
    [Theory]
    [InlineData(JobType.Force, 10L)]
    [InlineData(JobType.Incremental, 99L)]
    public async Task Reload_refreshes_the_tables_row_count_from_sql(JobType type, long expected)
    {
        var states = new PipelineStateStore(_options);
        states.Save(states.GetOrCreate(PipelineId) with
        {
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase) { [Entity] = new TableState { RowCount = 99 } },
        });

        await RunAsync(type, targetRows: 10, writeDelta: true);

        Assert.Equal(expected, new PipelineStateStore(_options).GetOrCreate(PipelineId).Tables[Entity].RowCount);
    }

    // Un punto de restauración deja sus tablas pendientes de recarga hasta que SQL las recarga de
    // verdad: solo una recarga las quita, y solo las que recargó; un Incremental no.
    [Theory]
    [InlineData(JobType.Force, new[] { "other" })]
    [InlineData(JobType.Incremental, new[] { Entity, "other" })]
    public async Task Only_a_reload_clears_the_tables_it_reloaded_from_the_pending_reload(JobType type, string[] expected)
    {
        var states = new PipelineStateStore(_options);
        states.Save(states.GetOrCreate(PipelineId) with { PendingReload = [Entity, "other"] });

        await RunAsync(type, targetRows: 10, writeDelta: true);

        Assert.Equal(expected, new PipelineStateStore(_options).GetOrCreate(PipelineId).PendingReload);
    }

    // Tabla vacía: la inserción directa salta la fila de borrado y no hay nada que borrar.
    [Fact]
    public async Task Delete_mode_into_an_empty_table_neither_inserts_nor_deletes_the_delete_row()
    {
        var merge = await RunAsync(JobType.Incremental, targetRows: 0, writeDelta: true, deletedId: Gone);

        var call = Assert.Single(merge.Calls);
        Assert.Equal(MergeMode.InsertIntoEmpty, call.Mode);
        Assert.DoesNotContain(Gone, call.Ids);
        Assert.Empty(merge.DeletedKeys);
    }

    private async Task<RecordingMergeExecutor> RunAsync(
        JobType type, long targetRows, bool writeDelta, Func<CancellationToken, Task>? mergeGate = null, TimeSpan? stallAlertAfter = null,
        Guid? deletedId = null, DeleteMode deleteMode = DeleteMode.Delete, int extraRows = 0,
        string pendingOwner = JobId)
    {
        // Lo que deja el ingest al registrar: la tabla pendiente de SQL con el id del job que la dejó.
        new PipelineStateStore(_options).Update(PipelineId, s => s with { PendingSql = new Dictionary<string, string> { [Entity] = pendingOwner } });

        var schema = new CdmEntitySchema
        {
            EntityName = Entity,
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
                new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
            ],
        };
        // La fila de borrado (si se pide) va en el consolidado y en el delta, como la deja el ingest.
        Dictionary<string, object?>[] deleteRows = deletedId is { } gone ? [DeleteRow(gone)] : [];
        var consolidatedPath = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity);
        var schemaPath = IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, Entity);
        await _parquet.UploadTextAsync(schemaPath, JsonSerializer.Serialize(schema, JsonDefaults.Options));
        await using (var consolidated = new MemoryStream())
        {
            await ParquetMaterializer.WriteToStreamAsync(consolidated, schema,
                [Row(Old1), Row(Old2), Row(Fresh), .. deleteRows, .. Enumerable.Range(0, extraRows).Select(_ => Row(Guid.NewGuid()))]);
            consolidated.Position = 0;
            await _parquet.UploadParquetAsync(consolidatedPath, consolidated);
        }

        var deltaPath = _manifests.GetDeltaPath(PipelineId, JobId, Entity);
        if (writeDelta)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(deltaPath)!);
            await using var delta = File.Create(deltaPath);
            await ParquetMaterializer.WriteToStreamAsync(delta, schema, [Row(Fresh), .. deleteRows]);
        }

        _manifests.Save(new IngestManifest
        {
            JobId = JobId,
            PipelineId = PipelineId,
            Entities =
            [
                new IngestEntityManifest
                {
                    Entity = Entity,
                    ParquetPath = consolidatedPath,
                    SchemaPath = schemaPath,
                    Snapshot = "s1",
                    HasDelta = true,
                },
            ],
        });

        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = type,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        var merge = new RecordingMergeExecutor(targetRows, mergeGate);
        var protector = new ConnectionSecretProtector(new EphemeralDataProtectionProvider());
        var connections = new ConnectionStore(_options, protector);
        var pipelines = new PipelineStore(_options);
        pipelines.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true, DeleteMode = deleteMode });
        var executor = new SqlExecutor(
            _jobs,
            TestPipelines.Create(_options, pipelines, connections),
            _manifests,
            new FakeSqlConnectionFactory(),
            merge,
            new ParquetOnlyAdlsFactory(_parquet),
            new AlertService(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new NoHttpClientFactory()),
            _options,
            NullLogger<SqlExecutor>.Instance,
            stateStore: new PipelineStateStore(_options))
        {
            StallAlertAfter = stallAlertAfter ?? TimeSpan.FromHours(1),
        };

        await executor.ExecuteAsync(new PipelineTask { Id = "task-sql", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Sql });
        return merge;
    }

    private static Dictionary<string, object?> Row(Guid id) => new()
    {
        ["Id"] = id,
        ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-08T10:00:00Z"),
    };

    private static Dictionary<string, object?> DeleteRow(Guid id) => new()
    {
        ["Id"] = id,
        ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-09T10:00:00Z"),
        ["IsDelete"] = true,
    };

    // Termina cuando el job tiene un evento con ese texto, o a los 10 s (el test fallará entonces).
    private Func<CancellationToken, Task> UntilEventAsync(string text) => async cancellationToken =>
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline
            && !(_jobs.Get(JobId)?.Events.Any(e => e.Message.Contains(text, StringComparison.Ordinal)) ?? false))
        {
            await Task.Delay(20, cancellationToken);
        }
    };

    private sealed record MergeCall(MergeMode Mode, List<Guid> Ids);

    // Registra modo y filas de cada MERGE; CountRows devuelve las filas simuladas del destino.
    // mergeGate simula una sentencia lenta o bloqueada: el MERGE no termina hasta que se completa.
    private sealed class RecordingMergeExecutor(long targetRows, Func<CancellationToken, Task>? mergeGate) : ISqlMergeExecutor
    {
        public List<MergeCall> Calls { get; } = [];

        public List<Guid> DeletedKeys { get; } = [];

        public List<int> KeyBatches { get; } = [];

        public bool OrphansDeleted { get; private set; }

        public void MarkOrphansDeleted() => OrphansDeleted = true;

        public ISourceKeySink CreateSourceKeySink(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion) =>
            new RecordingKeySink(this);

        public async Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            MergeMode mode, CancellationToken cancellationToken = default)
        {
            if (mergeGate is not null)
            {
                await mergeGate(cancellationToken);
            }

            var last = Calls.LastOrDefault();
            if (last is not null && last.Mode == mode)
            {
                last.Ids.AddRange(rows.Select(r => (Guid)r["Id"]!));
            }
            else
            {
                Calls.Add(new MergeCall(mode, rows.Select(r => (Guid)r["Id"]!).ToList()));
            }

            return rows.Count;
        }

        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("La etapa SQL debe indicar el modo de MERGE.");

        public Task<long> CountRowsAsync(
            SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(targetRows);

        public Task<int> DeleteOrphansAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> DeleteKeysAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> keys, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default)
        {
            DeletedKeys.AddRange(keys.Select(k => (Guid)k!));
            return Task.FromResult(keys.Count);
        }

        public Task<CdmEntitySchema> EnsureTableAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(cdmSchema);

        public Task<bool> TruncateTableAsync(
            SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    // Registra el tamaño de cada lote de claves que la etapa SQL manda al destino.
    private sealed class RecordingKeySink(RecordingMergeExecutor owner) : ISourceKeySink
    {
        public long Count { get; private set; }

        public Task AddAsync(IReadOnlyCollection<object?> keys, CancellationToken cancellationToken = default)
        {
            owner.KeyBatches.Add(keys.Count);
            Count += keys.Count;
            return Task.CompletedTask;
        }

        public Task<int> DeleteOrphansAsync(CancellationToken cancellationToken = default)
        {
            owner.MarkOrphansDeleted();
            return Task.FromResult(0);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeSqlConnectionFactory : ISqlConnectionFactory
    {
        public Task<SqlConnection> OpenAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SqlConnection());

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GetSchema(string connectionId) => "dbo";

        public SqlServerVersion GetSqlVersion(string connectionId) => SqlServerVersion.SqlServer2022;
    }

    private sealed class BytesParquetStore : IParquetStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _blobs = new(StringComparer.Ordinal);

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            content.CopyTo(ms);
            _blobs[blobPath] = ms.ToArray();
            return Task.CompletedTask;
        }

        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(_blobs[blobPath]));

        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_blobs.ContainsKey(blobPath));

        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default)
        {
            _blobs[blobPath] = System.Text.Encoding.UTF8.GetBytes(content);
            return Task.CompletedTask;
        }

        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(_blobs.TryGetValue(blobPath, out var bytes) ? System.Text.Encoding.UTF8.GetString(bytes) : null);

        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ParquetArtifact>>([]);
    }

    private sealed class ParquetOnlyAdlsFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(store);

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class NoHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new NotSupportedException();
    }
}
