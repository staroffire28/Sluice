using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// I5: rebobinar a un punto es volver a leer del lago los snapshots posteriores. Si la retención de
// origen ya borró alguno, el restore se rechaza en vez de perder sus cambios sin aviso.
public sealed partial class ParquetVersionsTests
{
    [Fact]
    public async Task Restore_se_rechaza_si_el_lago_ya_no_tiene_los_snapshots_posteriores_al_punto()
    {
        var (stateStore, orchestration) = OrchestrationWithLake(S3);
        await PublishTwoChangedTablesAsync(stateStore);

        var error = await Assert.ThrowsAsync<RestoreSnapshotsMissingException>(
            () => orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));

        Assert.Equal(S1, error.Snapshot);
        Assert.Equal(S3, error.OldestInLake);
        Assert.Equal(3, await CountAsync("a"));
        Assert.Equal(S2, stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
        Assert.Null(stateStore.GetOrCreate(PipelineId).RestoreInProgress);
    }

    [Fact]
    public async Task Restore_sigue_si_el_lago_conserva_el_punto()
    {
        var (stateStore, orchestration) = OrchestrationWithLake(S1, S2, S3);
        await PublishTwoChangedTablesAsync(stateStore);

        var job = await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1);

        Assert.NotNull(job);
        Assert.Equal(2, await CountAsync("a"));
        Assert.Equal(S1, stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    [Fact]
    public async Task Restore_sin_retencion_que_borre_no_mira_el_lago()
    {
        // Con la simulación activa (por defecto) la retención no borra nada: el lago no se consulta.
        var settings = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        settings.Save(new AppSettings { ParquetVersionDays = 3650 });
        var (stateStore, orchestration) = OrchestrationWithLake(settings, S3);
        await PublishTwoChangedTablesAsync(stateStore);

        Assert.NotNull(await orchestration.RestorePointAsync(AuditActor.Ui(), PipelineId, S1));
        Assert.Equal(S1, stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
    }

    private (PipelineStateStore State, OrchestrationService Orchestration) OrchestrationWithLake(params string[] lake) =>
        OrchestrationWithLake(null, lake);

    private (PipelineStateStore State, OrchestrationService Orchestration) OrchestrationWithLake(SettingsStore? settings, params string[] lake)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var factory = new LakeFactory(_store, lake);
        var stateStore = new PipelineStateStore(options);
        var pipelines = new SinglePipelineService(PipelineId);
        var orchestration = new OrchestrationService(
            options, pipelines, new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options)),
            new WorkerRegistry(options), new IngestManifestStore(options), new ReportStore(options),
            new ParquetArtifactService(pipelines, factory, _audit, options, new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options))), _audit, stateStore, settings: settings, adlsFactory: factory);
        return (stateStore, orchestration);
    }

    // El lago de origen solo lista sus carpetas de snapshot; el parquet va al store del test.
    private sealed class LakeFactory(IParquetStore store, IReadOnlyList<string> snapshots) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(new Lake(snapshots));

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class Lake(IReadOnlyList<string> snapshots) : IAdlsClient
    {
        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(snapshots);

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task TestAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<CdmEntitySchema> GetEntitySchemaAsync(string entity, string snapshot, string? settledSnapshot, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<string> StreamEntityCsvLinesAsync(string snapshot, string entity, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
