using System.Collections.Concurrent;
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

// Una tabla del manifest sin su parquet consolidado no puede pasar en silencio: antes SQL la marcaba
// "skipped" y el job cerraba Ok, y el reconcile la contaba con 0 filas. Y un fallo al contar una
// tabla en el reconcile cortaba la conciliación de todas las demás.
public sealed class MissingParquetEntityFailureTests : IDisposable
{
    private const string PipelineId = "pipe-f3";
    private const string JobId = "job-f3";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-missing-parquet-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly IngestManifestStore _manifests;
    private readonly BytesParquetStore _parquet = new();
    private readonly PipelineService _pipelines;

    private static readonly CdmEntitySchema Schema = new()
    {
        EntityName = "good",
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
        ],
    };

    public MissingParquetEntityFailureTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, TranslateEnums = false });
        _jobs = new JobService(new JobStore(_options));
        _manifests = new IngestManifestStore(_options);
        var store = new PipelineStore(_options);
        store.Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _pipelines = TestPipelines.Create(_options, store, new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider())));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Sql_marks_a_table_without_its_consolidated_as_failed_and_the_job_partial()
    {
        await SeedAsync("good");
        CreateJob(PipelineStage.Sql);
        var executor = new SqlExecutor(
            _jobs, _pipelines, _manifests, new FakeSqlConnectionFactory(), new CountingMergeExecutor(),
            new ParquetOnlyAdlsFactory(_parquet), Alerts(), _options, NullLogger<SqlExecutor>.Instance);

        await executor.ExecuteAsync(NewTask(PipelineStage.Sql));

        var job = _jobs.Get(JobId)!;
        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Equal("error", Assert.Single(job.Entities, e => e.Entity == "missing").Status);
        Assert.Equal("ok", Assert.Single(job.Entities, e => e.Entity == "good").Status);
        Assert.Contains(job.Events, e => e.MessageKey == "Event.Sql.MissingParquet" && e.Level == EventLevel.Error);
    }

    [Fact]
    public async Task Reconcile_skips_a_missing_or_failing_table_without_stopping_the_rest_and_ends_partial()
    {
        await SeedAsync("good", "broken");
        CreateJob(PipelineStage.Reconcile);
        var reports = new ReportStore(_options);
        var executor = new ReconcileExecutor(
            _jobs, _pipelines, new ReconcileService(new SettingsStore(_options), reports), _manifests,
            new ParquetOnlyAdlsFactory(_parquet), new FakeSqlConnectionFactory(), new CountingMergeExecutor(failFor: "broken"), Alerts());

        await executor.ExecuteAsync(NewTask(PipelineStage.Reconcile));

        var report = reports.GetLatestReconcile(PipelineId)!;
        var good = Assert.Single(report.Entities);
        Assert.Equal(("good", 1L, 1L), (good.Entity, good.SourceRows, good.DestinationRows));
        var job = _jobs.Get(JobId)!;
        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Contains(job.Events, e => e.MessageKey == "Event.Reconcile.MissingParquet");
        Assert.Contains(job.Events, e => e.MessageKey == "Event.Reconcile.EntityFailed");
    }

    // Una tabla que no se pudo contar deja de estar vigilada: el Partial avisa por el webhook, con una
    // sola alerta para todo el job que nombra la tabla.
    [Fact]
    public async Task Reconcile_alerts_once_when_a_table_has_no_consolidated_parquet()
    {
        await SeedAsync("good");
        CreateJob(PipelineStage.Reconcile);
        var webhook = new RecordingWebhookHandler();

        await CreateReconcileExecutor(webhook).ExecuteAsync(NewTask(PipelineStage.Reconcile));

        Assert.Equal(JobStatus.Partial, _jobs.Get(JobId)!.Status);
        var body = Assert.Single(webhook.Bodies);
        Assert.Contains("\"eventType\":\"pipeline.failure\"", body);
        Assert.Contains("\"stage\":\"reconcile\"", body);
        Assert.Contains("\"status\":\"warning\"", body);
        Assert.Contains("missing", body);
        Assert.DoesNotContain("good", body);
    }

    [Fact]
    public async Task Reconcile_alerts_once_with_the_reason_when_counting_a_table_throws()
    {
        // "missing" sin parquet y "broken" que lanza al contar: una sola alerta con las dos.
        await SeedAsync("good", "broken");
        CreateJob(PipelineStage.Reconcile);
        var webhook = new RecordingWebhookHandler();

        await CreateReconcileExecutor(webhook, failFor: "broken").ExecuteAsync(NewTask(PipelineStage.Reconcile));

        Assert.Equal(JobStatus.Partial, _jobs.Get(JobId)!.Status);
        var body = Assert.Single(webhook.Bodies);
        Assert.Contains("missing", body);
        Assert.Contains("\"eventType\":\"pipeline.failure\"", body);
        Assert.Contains("\"status\":\"warning\"", body);
        Assert.Contains("broken", body);
        Assert.Contains("Invalid object name", body);
    }

    // Diff es informativo: no marca el job ni alerta aunque no pueda contar una tabla.
    [Fact]
    public async Task Diff_does_not_alert_when_a_table_cannot_be_counted()
    {
        await SeedAsync("good");
        CreateJob(PipelineStage.Reconcile, JobType.Diff);
        var webhook = new RecordingWebhookHandler();

        await CreateReconcileExecutor(webhook).ExecuteAsync(NewTask(PipelineStage.Reconcile));

        Assert.NotEqual(JobStatus.Partial, _jobs.Get(JobId)!.Status);
        Assert.Empty(webhook.Bodies);
    }

    [Fact]
    public async Task Reconcile_without_failures_sends_no_alert()
    {
        await SeedAsync(includeMissing: false, "good");
        CreateJob(PipelineStage.Reconcile);
        var webhook = new RecordingWebhookHandler();

        await CreateReconcileExecutor(webhook).ExecuteAsync(NewTask(PipelineStage.Reconcile));

        Assert.NotEqual(JobStatus.Partial, _jobs.Get(JobId)!.Status);
        Assert.Empty(webhook.Bodies);
    }

    private ReconcileExecutor CreateReconcileExecutor(RecordingWebhookHandler webhook, string? failFor = null)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir, TranslateEnums = false, AlertWebhookUrl = "https://hook.example/reconcile" });
        return new ReconcileExecutor(
            _jobs, _pipelines, new ReconcileService(new SettingsStore(_options), new ReportStore(_options)), _manifests,
            new ParquetOnlyAdlsFactory(_parquet), new FakeSqlConnectionFactory(), new CountingMergeExecutor(failFor),
            new AlertService(options, new SettingsStore(options), NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(webhook)));
    }

    private Task SeedAsync(params string[] withParquet) => SeedAsync(includeMissing: true, withParquet);

    // El manifest lista "missing" (si includeMissing) además de las tablas con consolidado (una fila cada una).
    private async Task SeedAsync(bool includeMissing, params string[] withParquet)
    {
        foreach (var entity in withParquet)
        {
            await _parquet.UploadTextAsync(IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, entity),
                System.Text.Json.JsonSerializer.Serialize(Schema with { EntityName = entity }, JsonDefaults.Options));
            await using var stream = new MemoryStream();
            await ParquetMaterializer.WriteToStreamAsync(stream, Schema,
                [new() { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-06-08T10:00:00Z") }]);
            stream.Position = 0;
            await _parquet.UploadParquetAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, entity), stream);
        }

        _manifests.Save(new IngestManifest
        {
            JobId = JobId,
            PipelineId = PipelineId,
            Entities = [.. (includeMissing ? withParquet.Append("missing") : withParquet).Select(entity => new IngestEntityManifest
            {
                Entity = entity,
                ParquetPath = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, entity),
                SchemaPath = IngestManifestStore.GetConsolidatedSchemaBlobPath(PipelineId, entity),
                Snapshot = "s1",
            })],
        });
    }

    private void CreateJob(PipelineStage stage, JobType type = JobType.Incremental) =>
        _jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = type,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = stage,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

    private static PipelineTask NewTask(PipelineStage stage) =>
        new() { Id = $"task-{stage}", JobId = JobId, PipelineId = PipelineId, Stage = stage };

    private AlertService Alerts() =>
        new(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler()));

    // SQL de mentira: cuenta 1 fila por tabla (como el parquet sembrado); failFor falla al contar.
    private sealed class CountingMergeExecutor(string? failFor = null) : ISqlMergeExecutor
    {
        public Task<int> MergeEntityAsync(
            SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema,
            IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion,
            MergeMode mode, CancellationToken cancellationToken = default) =>
            Task.FromResult(rows.Count);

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
            entity == failFor
                ? throw new InvalidOperationException($"Invalid object name '{entity}'.")
                : Task.FromResult(1L);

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
