using System.Globalization;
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
using FakeAdlsClient = Sluice.Portal.Tests.IngestExecutorEntityIsolationTests.FakeAdlsClient;
using SingleAdlsClientFactory = Sluice.Portal.Tests.IngestExecutorEntityIsolationTests.SingleAdlsClientFactory;

namespace Sluice.Portal.Tests;

// La poda por niveles (#76) con los ajustes por defecto, como corre en producción: sin
// settings.json, 7 días de versiones. Un incremental que reemplaza el consolidado deja la versión
// anterior; el resto de tests construyen el executor sin SettingsStore y no lo ejercitan.
public sealed class ParquetPruneDefaultSettingsTests : IDisposable
{
    private const string PipelineId = "pipe-prune-defaults";
    private const string Entity = "good";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-prune-defaults-" + Guid.NewGuid().ToString("N"));

    public ParquetPruneDefaultSettingsTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task An_incremental_ingest_with_default_settings_keeps_the_replaced_version()
    {
        var now = DateTimeOffset.UtcNow;
        var (s1, s2, current) = (Folder(now.AddHours(-3)), Folder(now.AddHours(-2)), Folder(now.AddHours(-1)));
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        var jobs = new JobService(new JobStore(options));
        IParquetStore portal = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        var settings = new SettingsStore(options);
        Assert.False(File.Exists(Path.Combine(_dataDir, "settings.json")));

        await IngestAsync(options, jobs, portal, settings, "job-prune-1", [s1, current], s1, "11111111-1111-1111-1111-111111111111");
        Assert.Empty(await ParquetVersions.ListAllAsync(portal, PipelineId));

        await IngestAsync(options, jobs, portal, settings, "job-prune-2", [s1, s2, current], s2, "22222222-2222-2222-2222-222222222222");

        Assert.DoesNotContain(jobs.Get("job-prune-2")!.Events, e => e.Level == EventLevel.Warning);
        var version = Assert.Single((await ParquetVersions.ListAllAsync(portal, PipelineId)).GetValueOrDefault(Entity) ?? []);
        Assert.Equal(1, await portal.CountParquetRowsAsync(ParquetVersions.ParquetPath(PipelineId, Entity, version.Id)));
        Assert.Equal(2, await portal.CountParquetRowsAsync(IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity)));
    }

    private static async Task IngestAsync(
        IOptions<AppOptions> options, JobService jobs, IParquetStore portal, SettingsStore settings,
        string jobId, IReadOnlyList<string> snapshots, string snapshot, string id)
    {
        jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var client = new FakeAdlsClient(
            snapshots: snapshots,
            settledSnapshot: snapshots[^1],
            entitiesBySnapshot: new() { [snapshot] = [Entity] },
            schemaByEntity: new() { [Entity] = Schema() },
            csvByEntity: new() { [Entity] = $"{id},{snapshot[..10]}T10:00:00Z" });
        var connections = new ConnectionStore(
            options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            jobs,
            TestPipelines.Create(options, new PipelineStore(options), connections),
            new PipelineStateStore(options),
            new TablePauseStore(options),
            new SingleAdlsClientFactory(client, portal),
            new IngestManifestStore(options),
            options,
            NullLogger<IngestExecutor>.Instance,
            settings: settings);

        await executor.ExecuteAsync(new PipelineTask { Id = $"task-{jobId}", JobId = jobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });

        Assert.Equal(snapshot, new PipelineStateStore(options).GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    private static string Folder(DateTimeOffset at) =>
        at.UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", CultureInfo.InvariantCulture);

    private static CdmEntitySchema Schema() => new()
    {
        EntityName = Entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
        ],
    };
}
