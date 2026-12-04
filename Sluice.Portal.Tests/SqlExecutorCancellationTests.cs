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

// El driver de SQL traduce la cancelación (SIGTERM, redeploy, lease perdido) a una SqlException,
// que no es una OperationCanceledException. Con el token cancelado no es un fallo de la entidad:
// se propaga, el job no pasa a Error y el delta se conserva para la réplica que reclame la tarea.
public sealed class SqlExecutorCancellationTests : IDisposable
{
    private const string PipelineId = "pipe-cancel";
    private const string JobId = "job-cancel";
    private const string Entity = "account";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-sqlcancel-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly IngestManifestStore _manifests;
    private readonly JobService _jobs;
    private readonly BytesParquetStore _parquet = new();

    public SqlExecutorCancellationTests()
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
    public async Task A_merge_cut_by_cancellation_as_another_exception_is_not_an_entity_failure()
    {
        using var cts = new CancellationTokenSource();
        var executor = await ArrangeAsync(new CancellingMergeExecutor(cts));

        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync(
            new PipelineTask { Id = "task-sql", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Sql }, cts.Token));

        var job = _jobs.Get(JobId)!;
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.DoesNotContain(job.Entities, e => e.Status == "error");
        Assert.True(File.Exists(_manifests.GetDeltaPath(PipelineId, JobId, Entity)));
    }

    private async Task<SqlExecutor> ArrangeAsync(ISqlMergeExecutor merge)
    {
        var schema = new CdmEntitySchema
        {
            EntityName = Entity,
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            ],
        };
        Dictionary<string, object?>[] rows = [new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-08T10:00:00Z") }];
        var consolidatedPath = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity);
        var schemaPath = IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, Entity);
        await _parquet.UploadTextAsync(schemaPath, JsonSerializer.Serialize(schema, JsonDefaults.Options));
        await using (var consolidated = new MemoryStream())
        {
            await ParquetMaterializer.WriteToStreamAsync(consolidated, schema, rows);
            consolidated.Position = 0;
            await _parquet.UploadParquetAsync(consolidatedPath, consolidated);
        }

        var deltaPath = _manifests.GetDeltaPath(PipelineId, JobId, Entity);
        Directory.CreateDirectory(Path.GetDirectoryName(deltaPath)!);
        await using (var delta = File.Create(deltaPath))
        {
            await ParquetMaterializer.WriteToStreamAsync(delta, schema, rows);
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
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        var protector = new ConnectionSecretProtector(new EphemeralDataProtectionProvider());
        var connections = new ConnectionStore(_options, protector);
        var pipelines = new PipelineStore(_options);
        pipelines.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        return new SqlExecutor(
            _jobs,
            TestPipelines.Create(_options, pipelines, connections),
            _manifests,
            new FakeSqlConnectionFactory(),
            merge,
            new ParquetOnlyAdlsFactory(_parquet),
            new AlertService(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            _options,
            NullLogger<SqlExecutor>.Instance,
            stateStore: new PipelineStateStore(_options));
    }

    // El MERGE se corta a mitad: el token queda cancelado y la sentencia sale con otra excepción,
    // como la SqlException "Operation cancelled by user" del driver.
    private sealed class CancellingMergeExecutor(CancellationTokenSource cts) : ISqlMergeExecutor
    {
        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            MergeMode mode, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            throw new InvalidOperationException("Operation cancelled by user.");
        }

        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ISourceKeySink CreateSourceKeySink(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion) =>
            throw new NotSupportedException();

        public Task<long> CountRowsAsync(
            SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(10L);

        public Task<int> DeleteOrphansAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<int> DeleteKeysAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyCollection<object?> keys, SqlServerVersion sqlVersion,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<CdmEntitySchema> EnsureTableAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            Task.FromResult(cdmSchema);

        public Task<bool> TruncateTableAsync(
            SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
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
