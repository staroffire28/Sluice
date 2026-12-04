using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Filas que no llegan bien al destino: las que no traen un Id válido se descartan y las cortas (menos
// columnas que el esquema) se cargan con NULLs. Antes el job cerraba Ok con solo un aviso o nada; ahora
// queda en Partial.
public sealed class IngestExecutorDataLossPartialTests : IDisposable
{
    private const string PipelineId = "pipe-loss";
    private const string JobId = "job-loss";
    private const string S1 = "2026-06-08T10.00.00Z";
    private const string Current = "2026-06-08T11.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-loss-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_row_without_a_valid_id_leaves_the_job_partial()
    {
        var job = await RunAsync(
            "11111111-1111-1111-1111-111111111111,Alice,2026-06-08T10:00:00Z",
            ",Bob,2026-06-08T10:00:00Z");

        Assert.Equal(JobStatus.Partial, job.Status);
        Assert.Contains(job.Events, e => e.MessageKey == "Event.Ingest.RowsWithoutId");
    }

    [Fact]
    public async Task A_csv_row_shorter_than_the_schema_leaves_the_job_partial()
    {
        var job = await RunAsync(
            "11111111-1111-1111-1111-111111111111,Alice,2026-06-08T10:00:00Z",
            "22222222-2222-2222-2222-222222222222,Bob");

        Assert.Equal(JobStatus.Partial, job.Status);
        var warning = Assert.Single(job.Events, e => e.MessageKey == "Event.Ingest.ShortRows");
        Assert.Equal(EventLevel.Warning, warning.Level);
    }

    [Fact]
    public async Task Complete_rows_keep_the_job_running()
    {
        var job = await RunAsync("11111111-1111-1111-1111-111111111111,Alice,2026-06-08T10:00:00Z");

        Assert.Equal(JobStatus.Running, job.Status);
    }

    private async Task<Job> RunAsync(params string[] csvLines)
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        var jobs = new JobService(new JobStore(options));
        jobs.Create(new Job
        {
            Id = JobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            jobs,
            TestPipelines.Create(options, new PipelineStore(options), connections),
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new FakeAdlsFactory(new OneSnapshotClient(csvLines), new LocalParquetStore(Path.Combine(_dataDir, "parquet"))),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask { Id = "task-ingest", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        return jobs.Get(JobId)!;
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // Un snapshot cerrado con una tabla "acct" (Id, Name, SinkModifiedOn) y las líneas de CSV dadas.
    private sealed class OneSnapshotClient(string[] csvLines) : IAdlsClient
    {
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([S1, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["acct"]);

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CdmEntitySchema
            {
                EntityName = entity,
                Attributes =
                [
                    new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                    new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(100)" },
                    new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
                ],
            });

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var line in csvLines)
            {
                await Task.Yield();
                yield return line;
            }
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
