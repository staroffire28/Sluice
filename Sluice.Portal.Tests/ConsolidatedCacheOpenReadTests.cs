using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// ConsolidatedCache.OpenReadAsync: el único punto por el que la etapa SQL y la comparación de valores
// abren el consolidado para leerlo entero. Con un store que da ETag y tamaño usa la copia local si
// casa con el remoto en ese momento; si no, lee como siempre.
public sealed class ConsolidatedCacheOpenReadTests : IDisposable
{
    private const string PipelineId = "pipe-open";
    private const string Entity = "acct";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sluice-cache-open-" + Guid.NewGuid().ToString("N"));
    private readonly string _consolidated = IngestManifestStore.GetConsolidatedBlobPath(PipelineId, Entity);
    private readonly LocalParquetStore _files;
    private readonly ConsolidatedReadCacheStagesTests.Meter _meter = new();
    private readonly ConsolidatedReadCacheStagesTests.AdlsLikeStore _remote;
    private readonly ConsolidatedCache _cache;

    public ConsolidatedCacheOpenReadTests()
    {
        _files = new LocalParquetStore(Path.Combine(_root, "remote"));
        _remote = new ConsolidatedReadCacheStagesTests.AdlsLikeStore(_files, _meter, () => "test");
        _cache = new ConsolidatedCache(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task A_valid_copy_is_read_without_downloading()
    {
        await PutAsync(_consolidated, "vigente");
        Assert.Equal("vigente", await ReadAsync(_remote, _consolidated));
        _meter.TakeOpens();
        _meter.TakeHeads();

        Assert.Equal("vigente", await ReadAsync(_remote, _consolidated));

        Assert.Empty(_meter.TakeOpens());
        Assert.Single(_meter.TakeHeads(), h => h.Path == _consolidated);
    }

    // La caché está indexada por pipeline y entidad, no por ruta: una versión de la misma tabla tiene
    // otro ETag y no se sirve con la copia del consolidado vigente.
    [Fact]
    public async Task Another_path_of_the_same_table_is_not_served_from_the_copy()
    {
        var version = $"{ParquetVersions.Root}/{PipelineId}/{Entity}/v1.parquet";
        await PutAsync(_consolidated, "vigente");
        await PutAsync(version, "versión anterior");
        Assert.Equal("vigente", await ReadAsync(_remote, _consolidated));

        Assert.Equal("versión anterior", await ReadAsync(_remote, version));
        Assert.Equal("vigente", await ReadAsync(_remote, _consolidated));
    }

    // Sin ETag ni tamaño (dobles de test, o un store que no los da): se lee del store como hoy y no se
    // crea copia.
    [Fact]
    public async Task A_store_without_properties_reads_the_remote_and_keeps_no_copy()
    {
        await PutAsync(_consolidated, "vigente");

        Assert.Equal("vigente", await ReadAsync(new WithoutProperties(_remote), _consolidated));

        Assert.Single(_meter.TakeOpens(), o => o.Path == _consolidated);
        Assert.False(Directory.Exists(Path.Combine(_root, "data", "cache")));
    }

    // El parquet en el disco del portal ya es local: se lee directo, sin copia ni HEAD.
    [Fact]
    public async Task The_portal_disk_store_is_read_directly()
    {
        await PutAsync(_consolidated, "vigente");

        Assert.Equal("vigente", await ReadAsync(_files, _consolidated));

        Assert.Empty(_meter.TakeHeads());
        Assert.False(Directory.Exists(Path.Combine(_root, "data", "cache")));
    }

    // Si la copia no se puede escribir (aquí el temporal es una carpeta: como un disco lleno o sin
    // permisos), se lee del remoto como hoy en vez de fallar por la caché.
    [Fact]
    public async Task A_copy_that_cannot_be_written_falls_back_to_the_remote()
    {
        await PutAsync(_consolidated, "vigente");
        Directory.CreateDirectory(_cache.GetPath(PipelineId, Entity) + ".tmp");

        Assert.Equal("vigente", await ReadAsync(_remote, _consolidated));
    }

    private Task PutAsync(string blobPath, string content) =>
        _files.UploadParquetAsync(blobPath, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content)));

    private async Task<string> ReadAsync(IParquetStore store, string blobPath)
    {
        await using var stream = await _cache.OpenReadAsync(store, PipelineId, Entity, blobPath, CancellationToken.None);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private sealed class WithoutProperties(IParquetStore inner) : IParquetStore
    {
        public Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default) => inner.OpenParquetReadAsync(blobPath, cancellationToken);
        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => inner.UploadParquetAsync(blobPath, content, cancellationToken);
        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ParquetExistsAsync(blobPath, cancellationToken);
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => inner.DeleteParquetAsync(blobPath, cancellationToken);
        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListParquetAsync(prefix, cancellationToken);
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => inner.UploadTextAsync(blobPath, content, cancellationToken);
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ReadTextAsync(blobPath, cancellationToken);
    }
}
