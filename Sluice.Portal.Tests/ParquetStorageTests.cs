using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Parquet en el disco del portal (parquet_storage = portal) en vez de en ADLS, y la copia de los
// consolidados al cambiar de sitio.
public sealed class ParquetStorageTests : IDisposable
{
    private const string SourceId = "conn-src-a";
    private const string PipelineId = "pipe-a";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pqstore-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly ConnectionStore _connections;

    public ParquetStorageTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _connections = new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        _connections.SaveNew(new Connection
        {
            Id = SourceId,
            Name = "A",
            Role = ConnectionRole.Source,
            Type = "adls",
            Config = new() { ["account"] = "acct", ["container"] = "synapse", ["parquet_container"] = "parquet" },
        });
        new PipelineStore(_options).Save(new Pipeline { Id = PipelineId, Name = "A", SourceId = SourceId, DestinationId = "conn-dst-a" });
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_source_with_portal_storage_keeps_the_parquet_under_DATA_DIR()
    {
        var connection = _connections.GetById(SourceId)!;
        _connections.Save(connection with { Config = new(connection.Config) { [AdlsClientFactory.ParquetStorageKey] = "portal" } });
        var factory = new AdlsClientFactory(new StoreResolver(_connections), _options);

        var store = await factory.CreateParquetStoreAsync(SourceId);
        await store.UploadTextAsync($"{PipelineId}/custtable.schema.json", "{}");

        Assert.IsType<LocalParquetStore>(store);
        Assert.True(File.Exists(Path.Combine(_dataDir, "parquet", PipelineId, "custtable.schema.json")));
    }

    [Fact]
    public async Task Changing_the_storage_copies_the_consolidated_parquet_and_keeps_the_original()
    {
        var adls = new LocalParquetStore(Path.Combine(_dataDir, "adls-sim"));
        var portal = new LocalParquetStore(Path.Combine(_dataDir, "portal-sim"));
        await adls.UploadParquetAsync($"{PipelineId}/custtable.parquet", Bytes("consolidado"));
        await adls.UploadTextAsync($"{PipelineId}/custtable.schema.json", "{\"entityName\":\"custtable\"}");
        await adls.UploadParquetAsync($"{PipelineId}/job-1/custtable.parquet", Bytes("de un job"));
        var service = Service(new TwoStoresFactory(adls, portal));

        var (_, copied) = await service.UpdateAsync(AuditActor.Ui(), SourceId, WithStorage("portal"));

        Assert.Equal(1, copied);
        Assert.True(await portal.ParquetExistsAsync($"{PipelineId}/custtable.parquet"));
        Assert.Equal("{\"entityName\":\"custtable\"}", await portal.ReadTextAsync($"{PipelineId}/custtable.schema.json"));
        Assert.False(await portal.ParquetExistsAsync($"{PipelineId}/job-1/custtable.parquet"));
        Assert.True(await adls.ParquetExistsAsync($"{PipelineId}/custtable.parquet"));
        Assert.Equal("portal", _connections.GetById(SourceId)!.Config[AdlsClientFactory.ParquetStorageKey]);
    }

    [Fact]
    public async Task A_failed_copy_leaves_the_connection_as_it_was()
    {
        var adls = new LocalParquetStore(Path.Combine(_dataDir, "adls-sim"));
        await adls.UploadParquetAsync($"{PipelineId}/custtable.parquet", Bytes("consolidado"));
        var service = Service(new TwoStoresFactory(adls, portal: null));

        await Assert.ThrowsAsync<IOException>(() => service.UpdateAsync(AuditActor.Ui(), SourceId, WithStorage("portal")));

        Assert.False(_connections.GetById(SourceId)!.Config.ContainsKey(AdlsClientFactory.ParquetStorageKey));
    }

    private ConnectionService Service(IAdlsClientFactory factory) =>
        new(_connections, new PipelineStore(_options), factory, null!, new RecordingAuditLog(), new JobService(new JobStore(_options)), new TaskStore(_options, new SettingsStore(_options)), _options);

    private Connection WithStorage(string storage)
    {
        var connection = _connections.GetById(SourceId)!;
        return connection with { Config = new(connection.Config) { [AdlsClientFactory.ParquetStorageKey] = storage } };
    }

    private static MemoryStream Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    private sealed class StoreResolver(ConnectionStore store) : IConnectionResolver
    {
        public Connection? GetUnmasked(string id) => store.GetById(id);
    }

    // Simula los dos sitios con carpetas; portal null = el destino falla al escribir.
    private sealed class TwoStoresFactory(IParquetStore adls, IParquetStore? portal) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IParquetStore> CreateParquetStoreAsync(Connection connection, CancellationToken cancellationToken = default) =>
            connection.Config.GetValueOrDefault(AdlsClientFactory.ParquetStorageKey) == AdlsClientFactory.PortalParquetStorage
                ? Task.FromResult(portal ?? throw new IOException("disco lleno"))
                : Task.FromResult(adls);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
