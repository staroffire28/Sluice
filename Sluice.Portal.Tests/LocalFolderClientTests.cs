using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;

namespace Sluice.Portal.Tests;

// El origen simulado de las pruebas UAT: misma semántica que AdlsClient sobre carpetas, sin salir
// nunca de LOCAL_SOURCE_ROOT, y solo disponible cuando esa variable está definida.
public sealed class LocalFolderClientTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sluice-local-" + Guid.NewGuid().ToString("N"));

    public LocalFolderClientTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void WriteSource(string relative, string content)
    {
        var path = Path.Combine(_root, "synapse", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private LocalFolderClient Client() => new(_root, "synapse", "parquet");

    [Fact]
    public async Task Lists_snapshots_and_entities_like_synapse_link_skipping_system_folders()
    {
        WriteSource("Changelog/changelog.info", "2026-01-02T00.00.00Z\n");
        WriteSource("2026-01-01T00.00.00Z/account/1.csv", "a");
        WriteSource("2026-01-02T00.00.00Z/contact/1.csv", "c");
        WriteSource("2026-01-02T00.00.00Z/OptionsetMetadata/GlobalOptionsetMetadata.csv", "x");
        WriteSource("2026-01-02T00.00.00Z/_temp/1.csv", "x");
        WriteSource("Microsoft.Athena.TrickleFeedService/contact-model.json", "{}");

        var client = Client();

        Assert.Equal("2026-01-02T00.00.00Z", await client.GetSettledSnapshotAsync());
        Assert.Equal(["2026-01-01T00.00.00Z", "2026-01-02T00.00.00Z"], await client.ListSnapshotFoldersAsync());
        Assert.Equal(["contact"], await client.ListEntitiesAsync("2026-01-02T00.00.00Z"));
    }

    [Fact]
    public async Task Streams_entity_csv_lines_in_ordinal_file_order()
    {
        WriteSource("2026-01-01T00.00.00Z/account/b.csv", "3\n4");
        WriteSource("2026-01-01T00.00.00Z/account/a.csv", "1\n2\n");

        var lines = new List<string>();
        await foreach (var line in Client().StreamEntityCsvLinesAsync("2026-01-01T00.00.00Z", "account"))
        {
            lines.Add(line);
        }

        Assert.Equal(["1", "2", "3", "4"], lines);
    }

    // Completitud según el model.json de la raíz, como en un volcado real de Synapse Link: todas las
    // tablas del perfil, y "partitions" con la URL de cada CSV solo en las que cambiaron.
    private const string Snapshot = "2026-01-01T00.00.00Z";

    private void WriteModel(params (string Entity, string[] Files)[] entities) =>
        WriteSource($"{Snapshot}/model.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            name = "cdm",
            entities = entities.Select(e => e.Files.Length == 0
                ? (object)new { name = e.Entity }
                : new
                {
                    name = e.Entity,
                    partitions = e.Files.Select(f => new { name = f, location = $"https://acct.dfs.core.windows.net/synapse/{Snapshot}/{e.Entity}/{f}" }).ToArray(),
                }).ToArray(),
        }));

    private Task<SnapshotIntegrity> ValidateAsync() => Client().ValidateSnapshotAsync(Snapshot);

    [Fact]
    public async Task A_snapshot_whose_declared_partitions_all_have_data_is_complete()
    {
        WriteModel(("account", ["1.csv", "2026.csv"]), ("contact", []));
        WriteSource($"{Snapshot}/account/1.csv", "a\n");
        WriteSource($"{Snapshot}/account/2026.csv", "b\n");
        WriteSource($"{Snapshot}/account/extra.csv.lck", "lock");
        WriteSource($"{Snapshot}/Microsoft.Athena.TrickleFeedService/empty.csv", "");
        WriteSource($"{Snapshot}/OptionsetMetadata/OptionsetMetadata.csv", "x");

        var integrity = await ValidateAsync();

        Assert.True(integrity.IsComplete, integrity.Reason);
    }

    [Fact]
    public async Task A_declared_partition_that_is_missing_makes_it_incomplete()
    {
        WriteModel(("account", ["1.csv", "2026.csv"]));
        WriteSource($"{Snapshot}/account/1.csv", "a\n");

        var integrity = await ValidateAsync();

        Assert.False(integrity.IsComplete);
        Assert.Equal("account", integrity.IncompleteEntity);
        Assert.Contains("account/2026.csv", integrity.Reason);
    }

    [Fact]
    public async Task A_declared_partition_that_is_empty_makes_it_incomplete()
    {
        WriteModel(("account", ["1.csv"]));
        WriteSource($"{Snapshot}/account/1.csv", "");

        var integrity = await ValidateAsync();

        Assert.False(integrity.IsComplete);
        Assert.Equal("account", integrity.IncompleteEntity);
        Assert.Contains("empty", integrity.Reason);
    }

    [Fact]
    public async Task Table_folders_without_a_model_json_are_incomplete()
    {
        WriteSource($"{Snapshot}/account/1.csv", "a\n");

        var integrity = await ValidateAsync();

        Assert.False(integrity.IsComplete);
        Assert.Contains("model.json", integrity.Reason);
    }

    // Sin cambios en el intervalo: solo las tablas del perfil sin partitions, o la carpeta vacía que
    // Synapse crea a veces al reintentar (sin model.json). Nada que cargar, no está roto.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_snapshot_without_changes_is_complete(bool withModel)
    {
        Directory.CreateDirectory(Path.Combine(_root, "synapse", Snapshot));
        if (withModel)
        {
            WriteModel(("account", []), ("contact", []));
        }

        var integrity = await ValidateAsync();

        Assert.True(integrity.IsComplete, integrity.Reason);
    }

    [Theory]
    [InlineData("{ \"entities\": [ { \"name\": \"account\", \"partitions\": [")]
    [InlineData("[]")]
    [InlineData("{ \"entities\": [ null ] }")]
    [InlineData("{ \"entities\": [ \"account\" ] }")]
    [InlineData("{ \"entities\": [ { \"name\": \"account\", \"partitions\": [ 1 ] } ] }")]
    [InlineData("{ \"entities\": [ { \"name\": 7, \"partitions\": [ { \"location\": \"account/1.csv\" } ] } ] }")]
    [InlineData("{ \"entities\": [ { \"name\": \"account\", \"partitions\": [ { \"location\": { } } ] } ] }")]
    public async Task An_unreadable_model_json_is_incomplete(string modelJson)
    {
        WriteSource($"{Snapshot}/model.json", modelJson);
        WriteSource($"{Snapshot}/account/1.csv", "a\n");

        var integrity = await ValidateAsync();

        Assert.False(integrity.IsComplete);
        Assert.Contains("unreadable", integrity.Reason);
    }

    [Theory]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/account/1.csv", "account/1.csv")]
    [InlineData("https://acct.blob.core.windows.net/synapse/2026-01-01T00.00.00Z/my%20table/2026.csv", "my table/2026.csv")]
    [InlineData("account/1.csv", null)]
    [InlineData("2026-01-01T00.00.00Z/account/1.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2025-12-31T00.00.00Z/account/1.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/../account/1.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/account%5C..%5C..%5Cx.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/account%2F..%2F..%2Fx.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/%2E%2E/account/1.csv", null)]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/C:/Windows/x.csv", null)]
    public void Partition_locations_map_to_paths_inside_the_snapshot(string location, string? expected) =>
        Assert.Equal(expected, SnapshotManifest.RelativePath(Snapshot, location));

    // Synapse Link y la demo escriben siempre la URL completa del CSV: una location relativa, o que
    // intenta salir de la carpeta con "..\", deja el snapshot incompleto en vez de lanzar una excepción.
    [Theory]
    [InlineData("account/1.csv")]
    [InlineData("x\\..\\..\\y.csv")]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/x%5C..%5C..%5Cy.csv")]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/x%2F..%2F..%2F..%2Fy.csv")]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/%2E%2E/%2E%2E/y.csv")]
    [InlineData("https://acct.dfs.core.windows.net/synapse/2026-01-01T00.00.00Z/C:/Windows/y.csv")]
    public async Task A_relative_or_escaping_location_is_incomplete_without_throwing(string location)
    {
        WriteSource($"{Snapshot}/model.json", System.Text.Json.JsonSerializer.Serialize(new
        {
            entities = new[] { new { name = "account", partitions = new[] { new { name = "1", location } } } },
        }));
        WriteSource($"{Snapshot}/account/1.csv", "a\n");

        var integrity = await ValidateAsync();

        Assert.False(integrity.IsComplete);
        Assert.Equal("account", integrity.IncompleteEntity);
        Assert.Contains("outside the snapshot folder", integrity.Reason);
    }

    [Fact]
    public async Task Parquet_round_trip_lists_paths_relative_to_the_parquet_folder()
    {
        var client = Client();
        await client.UploadParquetAsync("pipe-a/consolidated/account.parquet", new MemoryStream([1, 2, 3]));

        var artifacts = await client.ListParquetAsync("pipe-a");

        var artifact = Assert.Single(artifacts);
        Assert.Equal("pipe-a/consolidated/account.parquet", artifact.Path);
        Assert.Equal(3, artifact.SizeBytes);
        Assert.True(await client.ParquetExistsAsync("pipe-a/consolidated/account.parquet"));
        Assert.Empty(await client.ListParquetAsync("pipe-missing"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("../../etc")]
    public async Task Paths_cannot_escape_the_root(string path)
    {
        var client = Client();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ParquetExistsAsync(path + "/x.parquet"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListEntitiesAsync(path));
        Assert.Throws<InvalidOperationException>(() => new LocalFolderClient(_root, path, null));
    }

    [Fact]
    public async Task Deleting_a_snapshot_only_accepts_snapshot_folders()
    {
        WriteSource("2026-01-01T00.00.00Z/account/1.csv", "a");
        var client = Client();

        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteSnapshotFolderAsync("Changelog"));
        await client.DeleteSnapshotFolderAsync("2026-01-01T00.00.00Z");

        Assert.Empty(await client.ListSnapshotFoldersAsync());
    }

    [Fact]
    public async Task Factory_builds_the_local_client_only_when_the_root_is_configured()
    {
        WriteSource("Changelog/changelog.info", "2026-01-01T00.00.00Z");
        var resolver = new SingleConnection(new Connection
        {
            Id = "conn-src-local",
            Name = "Local",
            Role = ConnectionRole.Source,
            Type = AdlsClientFactory.LocalType,
            Config = new Dictionary<string, string?> { ["container"] = "synapse", ["parquet_container"] = "parquet" },
        });

        var enabled = new AdlsClientFactory(resolver, Options.Create(new AppOptions { LocalSourceRoot = _root }));
        var disabled = new AdlsClientFactory(resolver, Options.Create(new AppOptions()));

        Assert.IsType<LocalFolderClient>(await enabled.CreateAsync("conn-src-local"));
        Assert.IsType<LocalFolderClient>(await enabled.CreateParquetStoreAsync("conn-src-local"));
        var (ok, message) = await enabled.TestAsync("conn-src-local");
        Assert.True(ok, message);
        Assert.Contains("2026-01-01T00.00.00Z", message);

        await Assert.ThrowsAsync<InvalidOperationException>(() => disabled.CreateAsync("conn-src-local"));
        Assert.False((await disabled.TestAsync("conn-src-local")).Ok);
    }

    private sealed class SingleConnection(Connection connection) : IConnectionResolver
    {
        public Connection? GetUnmasked(string id) => id == connection.Id ? connection : null;
    }
}
