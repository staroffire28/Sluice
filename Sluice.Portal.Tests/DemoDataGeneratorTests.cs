using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Demo;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// El generador del modo demo escribe lo que el origen local de Sluice sabe leer: se comprueba con
// el propio LocalFolderClient y el lector de CSV, como lo hace el ingest.
public sealed class DemoDataGeneratorTests : IDisposable
{
    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-13T09:00:00Z");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sluice-demo-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private LocalFolderClient Client() => new(_root, DemoDataGenerator.Container, DemoDataGenerator.ParquetContainer);

    private async Task<List<Dictionary<string, object?>>> RowsAsync(string snapshot, string entity)
    {
        var client = Client();
        var schema = await client.GetEntitySchemaAsync(entity, snapshot, null);
        var rows = new List<Dictionary<string, object?>>();
        await foreach (var row in CsvEntityReader.ReadRowsAsync(client.StreamEntityCsvLinesAsync(snapshot, entity), schema))
        {
            rows.Add(row);
        }

        return rows;
    }

    [Fact]
    public async Task Initialize_writes_a_closed_snapshot_and_opens_the_next_one()
    {
        new DemoDataGenerator(_root).Initialize(Start);
        var client = Client();

        var folders = await client.ListSnapshotFoldersAsync();
        Assert.Equal(2, folders.Count);
        // El changelog nombra la carpeta en curso; la anterior es la que se procesa.
        Assert.Equal(folders[1], await client.GetSettledSnapshotAsync());
        Assert.Equal(DemoDataGenerator.EntityNames.Order(), (await client.ListEntitiesAsync(folders[0])).Order());

        var schema = await client.GetEntitySchemaAsync("custtable", folders[0], null);
        Assert.Contains(schema.Attributes, a => a.Name == "IsDelete" && a.SqlType == "BIT");
        Assert.Contains(schema.Attributes, a => a.Name == "versionnumber" && a.SqlType == "BIGINT");

        var customers = await RowsAsync(folders[0], "custtable");
        Assert.Equal(120, customers.Count);
        Assert.All(customers, r => Assert.Equal(false, r["IsDelete"]));
        Assert.Contains("custtable", await client.ReadGlobalOptionsetMetadataCsvAsync(folders[0]));
    }

    [Fact]
    public async Task Seal_closes_the_open_snapshot_with_inserts_updates_and_a_delete()
    {
        var generator = new DemoDataGenerator(_root);
        generator.Initialize(Start);
        var opened = await Client().GetSettledSnapshotAsync();

        var sealedFolder = generator.Seal(Start.AddMinutes(5));

        Assert.Equal(opened, sealedFolder);
        var folders = await Client().ListSnapshotFoldersAsync();
        Assert.Equal(3, folders.Count);
        Assert.Equal(folders[2], await Client().GetSettledSnapshotAsync());

        var customers = await RowsAsync(sealedFolder, "custtable");
        Assert.Equal(4 + 3 + 1, customers.Count);
        var delete = Assert.Single(customers, r => (bool?)r["IsDelete"] == true);
        Assert.Null(delete["name"]);
        // Los cambios y el borrado apuntan a filas de la carga inicial (mismo Id).
        var initialIds = (await RowsAsync(folders[0], "custtable")).Select(r => r["Id"]).ToHashSet();
        Assert.Equal(4, customers.Count(r => initialIds.Contains(r["Id"])));
        Assert.Equal(customers.Count, customers.Select(r => (long)r["versionnumber"]!).Distinct().Count());
    }

    // Cada snapshot cerrado lleva su model.json con las partitions, como Synapse Link: el ingest lo
    // da por completo. La carpeta en curso aún no tiene datos ni model.json.
    [Fact]
    public async Task Closed_snapshots_pass_the_completeness_check()
    {
        var generator = new DemoDataGenerator(_root);
        generator.Initialize(Start);
        generator.Seal(Start.AddMinutes(5));
        var client = Client();
        var folders = await client.ListSnapshotFoldersAsync();

        foreach (var closed in folders.SkipLast(1))
        {
            var integrity = await client.ValidateSnapshotAsync(closed);
            Assert.True(integrity.IsComplete, integrity.Reason);
            Assert.True(File.Exists(Path.Combine(_root, DemoDataGenerator.Container, closed, "model.json")));
        }

        Assert.False(File.Exists(Path.Combine(_root, DemoDataGenerator.Container, folders[^1], "model.json")));
    }

    [Fact]
    public async Task Initialize_does_not_rewrite_an_existing_demo()
    {
        var generator = new DemoDataGenerator(_root);
        generator.Initialize(Start);
        generator.Seal(Start.AddMinutes(5));

        new DemoDataGenerator(_root).Initialize(Start.AddMinutes(10));

        Assert.Equal(3, (await Client().ListSnapshotFoldersAsync()).Count);
    }
}
