using System.Runtime.CompilerServices;
using System.Security.Cryptography;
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

// Con el parquet en ADLS, cada run que tocaba una tabla bajaba su consolidado entero. Ahora el run
// guarda el consolidado que publica como copia local y el siguiente la usa si el remoto no cambió
// (mismo ETag y tamaño). Si cambió, o la copia está cortada, lo baja de nuevo.
public sealed class ConsolidatedCacheTests : IDisposable
{
    private const string PipelineId = "pipe-cache";
    private const string Entity = "acct";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-consolidated-cache-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly RemoteStore _remote;
    private readonly LakeClient _lake = new();
    private readonly string _consolidated = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity);
    private int _jobCount;

    public ConsolidatedCacheTests()
    {
        Directory.CreateDirectory(_dataDir);
        DataDirectoryInitializer.EnsureLayout(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "Sales", SourceId = "src-1", DestinationId = "dst-1", Enabled = true });
        _jobs = new JobService(new JobStore(_options));
        _remote = new RemoteStore(new LocalParquetStore(Path.Combine(_dataDir, "remote")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Medida: sin caché, cada run con consolidado previo lo bajaba entero (1 descarga por run).
    // Con caché, el segundo run no baja nada y su consolidado tiene las filas de los dos snapshots.
    [Fact]
    public async Task The_next_run_uses_the_local_copy_instead_of_downloading_the_consolidated()
    {
        await RunAsync("2026-06-08T10.00.00Z");
        _remote.Opened.Clear();

        await RunAsync("2026-06-08T11.00.00Z");

        Assert.Equal(0, _remote.Opened.Count(path => path == _consolidated));
        Assert.Equal(2, await _remote.CountParquetRowsAsync(_consolidated));
    }

    // Alguien cambió el consolidado remoto (otro ETag): la copia ya no sirve y se baja.
    [Fact]
    public async Task A_remote_change_makes_the_run_download_again()
    {
        await RunAsync("2026-06-08T10.00.00Z");
        await RunAsync("2026-06-08T11.00.00Z");
        _remote.ChangeETag(_consolidated);
        _remote.Opened.Clear();

        await RunAsync("2026-06-08T12.00.00Z");

        Assert.Equal(1, _remote.Opened.Count(path => path == _consolidated));
        Assert.Equal(3, await _remote.CountParquetRowsAsync(_consolidated));
    }

    // Copia cortada (tamaño distinto del remoto): no se usa, se baja.
    [Fact]
    public async Task A_truncated_local_copy_is_not_used()
    {
        await RunAsync("2026-06-08T10.00.00Z");
        var cached = new ConsolidatedCache(_dataDir).GetPath(PipelineId, Entity);
        await using (var file = File.OpenWrite(cached))
        {
            file.SetLength(file.Length / 2);
        }

        _remote.Opened.Clear();
        await RunAsync("2026-06-08T11.00.00Z");

        Assert.Equal(1, _remote.Opened.Count(path => path == _consolidated));
        Assert.Equal(2, await _remote.CountParquetRowsAsync(_consolidated));
    }

    private async Task RunAsync(string snapshot)
    {
        _lake.Add(snapshot);
        var jobId = $"job-{++_jobCount}";
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "pending", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        var connections = new ConnectionStore(
            _options,
            new Sluice.Portal.Services.Connections.ConnectionSecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        var executor = new IngestExecutor(
            _jobs,
            TestPipelines.Create(_options, new PipelineStore(_options), connections),
            new PipelineStateStore(_options),
            new TablePauseStore(_options),
            new FakeAdlsFactory(_lake, _remote),
            new IngestManifestStore(_options),
            _options,
            NullLogger<IngestExecutor>.Instance);

        await executor.ExecuteAsync(new PipelineTask { Id = $"task-{jobId}", JobId = jobId, PipelineId = PipelineId, Stage = PipelineStage.Ingest });
        Assert.Equal(JobStatus.Running, _jobs.Get(jobId)!.Status);
    }

    // Un almacén "remoto" (no es LocalParquetStore) que da ETag (hash del contenido) y tamaño como
    // ADLS, y anota qué ficheros se abren para leer (cada apertura es una descarga).
    private sealed class RemoteStore(LocalParquetStore inner) : IParquetStore
    {
        private readonly Dictionary<string, string> _salt = new(StringComparer.Ordinal);

        public List<string> Opened { get; } = [];

        // Como si alguien hubiera reescrito el fichero remoto: otro ETag con el mismo contenido.
        public void ChangeETag(string blobPath) => _salt[blobPath] = Guid.NewGuid().ToString("N");

        public async Task<ParquetFileProperties?> GetParquetPropertiesAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            await using var stream = await inner.OpenParquetReadAsync(blobPath, cancellationToken);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            return new ParquetFileProperties(hash + _salt.GetValueOrDefault(blobPath), stream.Length);
        }

        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            Opened.Add(blobPath);
            return inner.OpenParquetReadAsync(blobPath, cancellationToken);
        }

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => inner.UploadParquetAsync(blobPath, content, cancellationToken);
        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ParquetExistsAsync(blobPath, cancellationToken);
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => inner.DeleteParquetAsync(blobPath, cancellationToken);
        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListParquetAsync(prefix, cancellationToken);
        public Task<long> CountParquetRowsAsync(string blobPath, bool excludeDeleteRows = false, CancellationToken cancellationToken = default) => ((IParquetStore)inner).CountParquetRowsAsync(blobPath, excludeDeleteRows, cancellationToken);
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => inner.UploadTextAsync(blobPath, content, cancellationToken);
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ReadTextAsync(blobPath, cancellationToken);
        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) => ((IParquetStore)inner).MoveAsync(fromPath, toPath, cancellationToken);
    }

    private sealed class FakeAdlsFactory(IAdlsClient client, IParquetStore store) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(client);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult(store);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => Task.FromResult((true, "ok"));
    }

    // Snapshots que se van añadiendo, cada uno con una fila nueva de acct; la carpeta en escritura va
    // una hora después de la última.
    private sealed class LakeClient : IAdlsClient
    {
        private readonly List<string> _snapshots = [];

        public void Add(string snapshot) => _snapshots.Add(snapshot);

        private string Current => SnapshotFolderTime.TryParse(_snapshots[^1], out var last)
            ? last.AddHours(1).UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", System.Globalization.CultureInfo.InvariantCulture)
            : throw new InvalidOperationException();

        public Task TestAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string?> GetSettledSnapshotAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(Current);

        public Task<DateTimeOffset?> GetChangelogLastModifiedAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);

        public Task<IReadOnlyList<string>> ListSnapshotFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([.. _snapshots, Current]);

        public Task<SnapshotIntegrity> ValidateSnapshotAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SnapshotIntegrity(true, null, null));

        public Task<IReadOnlyList<string>> ListEntitiesAsync(string snapshot, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([Entity]);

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
            var id = new Guid(MD5.HashData(System.Text.Encoding.UTF8.GetBytes(snapshot)));
            yield return $"{id},2026-06-08T10:00:00Z";
        }

        public Task<string?> ReadGlobalOptionsetMetadataCsvAsync(string snapshot, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task DeleteSnapshotFolderAsync(string snapshotFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
