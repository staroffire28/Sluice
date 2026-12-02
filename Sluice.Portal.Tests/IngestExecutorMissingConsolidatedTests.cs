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

// Una tabla ya cargada (en el estado) cuyo consolidado falta y que no tiene versiones (p. ej. con las
// versiones a 0 días alguien lo borró): el ingest no la reconstruye solo con los snapshots nuevos,
// porque la historia se perdería en silencio y un Reload borraría en SQL las filas que faltan.
public sealed class IngestExecutorMissingConsolidatedTests : IDisposable
{
    private const string PipelineId = "pipe-missing";
    private const string JobId = "job-missing";
    private const string S1 = "2026-06-08T10.00.00Z";
    private const string S2 = "2026-06-08T11.00.00Z";
    private const string Current = "2026-06-08T12.00.00Z";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-ingest-missing-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Solo esa tabla se para (D3): queda en error con el mensaje para el operador y fuera del manifest,
    // y la otra tabla del pipeline se consolida y se carga.
    [Fact]
    public async Task A_table_in_the_state_without_a_consolidated_or_versions_fails_only_that_table()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        var states = new PipelineStateStore(options);
        states.Save(states.GetOrCreate(PipelineId) with
        {
            LastProcessedSnapshot = S1,
            Tables = new Dictionary<string, TableState>(StringComparer.OrdinalIgnoreCase) { ["acct"] = new TableState { RowCount = 10, LastSnapshot = S1 } },
        });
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
        var portal = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        var executor = new IngestExecutor(
            jobs,
            TestPipelines.Create(options, new PipelineStore(options), connections),
            states,
            new TablePauseStore(options),
            new FakeAdlsFactory(new OneSnapshotClient(), portal),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(
            new PipelineTask { Id = "task-ingest", JobId = JobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });

        var job = jobs.Get(JobId)!;
        Assert.Equal(JobStatus.Partial, job.Status);
        var acct = job.Entities.Single(e => e.Entity == "acct");
        Assert.Equal("error", acct.Status);
        Assert.Contains("falta el parquet consolidado de una tabla ya cargada", acct.Message);
        Assert.Contains(job.Events, e => e.Level == EventLevel.Error && e.Message.Contains("falta el parquet consolidado", StringComparison.Ordinal));
        Assert.Equal("ok", job.Entities.Single(e => e.Entity == "other").Status);
        Assert.Equal("other", Assert.Single(new IngestManifestStore(options).Load(PipelineId, JobId)!.Entities).Entity);
        Assert.False(await portal.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "acct")));
        Assert.True(await portal.ParquetExistsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, "other")));
        var state = new PipelineStateStore(options).GetOrCreate(PipelineId);
        Assert.Equal(S1, state.LastProcessedSnapshot);
        Assert.Equal(S1, state.Tables["acct"].LastSnapshot);
        Assert.Equal(S2, state.Tables["other"].LastSnapshot);
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // S1 ya procesado; S2 cerrado con una fila de acct y otra de other.
    private sealed class OneSnapshotClient : IAdlsClient
    {
        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([S1, S2, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(["acct", "other"]);

        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CdmEntitySchema
            {
                EntityName = entity,
                Attributes =
                [
                    new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                    new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
                ],
            });

        public async IAsyncEnumerable<string> StreamEntityCsvLinesAsync(
            string snapshot, string entity, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return "11111111-1111-1111-1111-111111111111,2026-06-08T11:00:00Z";
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
