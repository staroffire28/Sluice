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
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Las claves de las filas borradas en F&O (DeleteMode.Delete) llegan a SQL lote a lote, como las del
// Reload, y no se juntan todas en memoria; contra una tabla vacía ni se juntan. Saber si la tabla está
// vacía no recorre la tabla con COUNT_BIG.
public sealed class SqlExecutorDeleteBatchTests : IDisposable
{
    private const string PipelineId = "pipe-del-batch";
    private const string JobId = "job-del-batch";
    private const string Entity = "account";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-sqldelbatch-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly IngestManifestStore _manifests;
    private readonly JobService _jobs;
    private readonly BytesParquetStore _parquet = new();

    public SqlExecutorDeleteBatchTests()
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

    [Fact]
    public async Task Source_deletes_reach_sql_batch_by_batch()
    {
        var deletes = 2 * SqlMergeExecutor.BatchSize + 5;
        var merge = await RunAsync(hasRows: true, deleteRows: deletes);

        Assert.Equal(deletes, merge.DeleteBatches.Sum());
        Assert.Equal(3, merge.DeleteBatches.Count);
        Assert.All(merge.DeleteBatches, size => Assert.True(size <= SqlMergeExecutor.BatchSize));
        Assert.Contains(_jobs.Get(JobId)!.Events, e => e.MessageKey == "Event.Sql.SourceDeletesApplied");
    }

    // Tabla vacía: no hay nada que borrar, así que las claves ni se juntan ni van a SQL.
    [Fact]
    public async Task Into_an_empty_table_no_delete_keys_are_sent()
    {
        var merge = await RunAsync(hasRows: false, deleteRows: 10);

        Assert.Empty(merge.DeleteBatches);
        Assert.Equal(MergeMode.InsertIntoEmpty, merge.Modes.Single());
    }

    // Elegir el modo usa HasRowsAsync; CountRowsAsync solo cuenta al final, para el recuento de la tabla.
    [Fact]
    public async Task Choosing_the_load_mode_does_not_count_the_table()
    {
        var merge = await RunAsync(hasRows: true, deleteRows: 0);

        Assert.Equal(1, merge.HasRowsCalls);
        Assert.Equal(1, merge.CountCalls);
    }

    private async Task<RecordingMergeExecutor> RunAsync(bool hasRows, int deleteRows)
    {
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
        var at = DateTimeOffset.Parse("2026-06-08T10:00:00Z");
        var consolidatedPath = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity);
        var schemaPath = IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, Entity);
        await _parquet.UploadTextAsync(schemaPath, JsonSerializer.Serialize(schema, JsonDefaults.Options));
        await using (var consolidated = new MemoryStream())
        {
            await ParquetMaterializer.WriteToStreamAsync(consolidated, schema,
            [
                new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = at },
                .. Enumerable.Range(0, deleteRows).Select(_ => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = at, ["IsDelete"] = true }),
            ]);
            consolidated.Position = 0;
            await _parquet.UploadParquetAsync(consolidatedPath, consolidated);
        }

        _manifests.Save(new IngestManifest
        {
            JobId = JobId,
            PipelineId = PipelineId,
            Entities = [new IngestEntityManifest { Entity = Entity, ParquetPath = consolidatedPath, SchemaPath = schemaPath, Snapshot = "s1" }],
        });
        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = JobType.Force,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        var merge = new RecordingMergeExecutor(hasRows);
        var pipelines = new PipelineStore(_options);
        pipelines.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true, DeleteMode = DeleteMode.Delete });
        var executor = new SqlExecutor(
            _jobs,
            TestPipelines.Create(_options, pipelines, new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()))),
            _manifests,
            new FakeSqlConnectionFactory(),
            merge,
            new ParquetOnlyAdlsFactory(_parquet),
            new AlertService(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            _options,
            NullLogger<SqlExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask { Id = "task-sql", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Sql });
        return merge;
    }

    private sealed class RecordingMergeExecutor(bool hasRows) : ISqlMergeExecutor
    {
        public List<int> DeleteBatches { get; } = [];

        public List<MergeMode> Modes { get; } = [];

        public int HasRowsCalls { get; private set; }

        public int CountCalls { get; private set; }

        public Task<bool> HasRowsAsync(
            SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default)
        {
            HasRowsCalls++;
            return Task.FromResult(hasRows);
        }

        public Task<long> CountRowsAsync(
            SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default)
        {
            CountCalls++;
            return Task.FromResult(hasRows ? 10L : 0L);
        }

        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            MergeMode mode, CancellationToken cancellationToken = default)
        {
            if (!Modes.Contains(mode))
            {
                Modes.Add(mode);
            }

            return Task.FromResult(rows.Count);
        }

        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> DeleteKeysAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> keys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default)
        {
            DeleteBatches.Add(keys.Count);
            return Task.FromResult(keys.Count);
        }

        public ISourceKeySink CreateSourceKeySink(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion) =>
            new NoKeySink();

        public Task<int> DeleteOrphansAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<CdmEntitySchema> EnsureTableAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(cdmSchema);

        public Task<bool> TruncateTableAsync(
            SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class NoKeySink : ISourceKeySink
    {
        public long Count { get; private set; }

        public Task AddAsync(IReadOnlyCollection<object?> keys, CancellationToken cancellationToken = default)
        {
            Count += keys.Count;
            return Task.CompletedTask;
        }

        public Task<int> DeleteOrphansAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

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
}
