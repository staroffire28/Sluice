using System.Text;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Azure.Storage.Files.DataLake;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;
using Xunit.Abstractions;

namespace Sluice.Portal.Tests;

// T6 en vivo: lo mismo que AdlsClientSdkDoubleTests, pero contra una cuenta ADLS Gen2 real.
// Solo corre con SLUICE_T6_ACCOUNT y SLUICE_T6_CONTAINER definidas; sin ellas se omite
// (AdlsLiveFact), así la suite normal nunca toca Azure. Usa la sesión de `az` (AzureCliCredential) y un
// único container, que hace de origen y de destino de parquet, y cuyo nombre tiene que empezar por
// "sluice-t6-": ningún test construye otro nombre de container ni lista los de la cuenta.
public sealed class AdlsLiveTests(ITestOutputHelper output)
{
    private const string Snapshot = "2026-01-01T00.00.00Z";
    private const string OtherSnapshot = "2026-01-02T00.00.00Z";
    private const string CdmFolder = "Microsoft.Athena.TrickleFeedService";

    private static readonly string? Account = Environment.GetEnvironmentVariable("SLUICE_T6_ACCOUNT");
    private static readonly string? Container = Environment.GetEnvironmentVariable("SLUICE_T6_CONTAINER");

    private readonly string _run = $"run-{Guid.NewGuid():N}"[..12];

    private bool Enabled()
    {
        if (string.IsNullOrWhiteSpace(Account) || string.IsNullOrWhiteSpace(Container))
        {
            output.WriteLine("OMITIDO: sin SLUICE_T6_ACCOUNT / SLUICE_T6_CONTAINER");
            return false;
        }

        if (!Container.StartsWith("sluice-t6-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"El container de T6 debe empezar por 'sluice-t6-': '{Container}'.");
        }

        return true;
    }

    private static DataLakeServiceClient Service() =>
        new(new Uri($"https://{Account}.dfs.core.windows.net"), new AzureCliCredential());

    private static AdlsClient Client() =>
        new(Service(), new AdlsConnectionSettings(Account!, Container!, "", "", "", Container));

    private static DataLakeFileSystemClient Lake() => Service().GetFileSystemClient(Container);

    // ADLS rechaza subir un stream vacío (400, Content-Length 0 en el append): el fichero vacío se crea.
    private static async Task PutAsync(string path, string content)
    {
        if (content.Length == 0)
        {
            await Lake().GetFileClient(path).CreateAsync();
            return;
        }

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        await Lake().GetFileClient(path).UploadAsync(stream, overwrite: true);
    }

    private static async Task<bool> ExistsAsync(string path) => (await Lake().GetFileClient(path).ExistsAsync()).Value;

    private static async Task<byte[]> ParquetBytesAsync(int rows)
    {
        var schema = new CdmEntitySchema
        {
            EntityName = "account",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(MAX)" },
            ],
        };
        using var parquet = new MemoryStream();
        await ParquetMaterializer.WriteToStreamAsync(parquet, schema, Enumerable.Range(0, rows)
            .Select(i => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["Name"] = $"n{i}" })
            .ToArray());
        return parquet.ToArray();
    }

    // ---- Move ----

    [AdlsLiveFact]
    public async Task Moving_creates_the_parent_folder_and_renames_to_a_new_path()
    {
        if (!Enabled())
        {
            return;
        }

        var client = Client();
        await client.UploadTextAsync($"{_run}/p1/account.parquet", "data");

        await client.MoveAsync($"{_run}/p1/account.parquet", $"{_run}/p1/versions/account/v1.parquet");

        Assert.False(await ExistsAsync($"{_run}/p1/account.parquet"));
        Assert.Equal("data", await client.ReadTextAsync($"{_run}/p1/versions/account/v1.parquet"));
    }

    // La pregunta abierta de T6: el contrato de MoveAsync pide que el destino no exista porque no se
    // sabía qué hace ADLS si existe. Este test lo registra; vale cualquiera de los dos resultados
    // coherentes (sobrescribe, o falla sin tocar nada).
    [AdlsLiveFact]
    public async Task Moving_onto_an_existing_destination()
    {
        if (!Enabled())
        {
            return;
        }

        var client = Client();
        await client.UploadTextAsync($"{_run}/a.parquet", "A");
        await client.UploadTextAsync($"{_run}/b.parquet", "B");

        RequestFailedException? failure = null;
        try
        {
            await client.MoveAsync($"{_run}/a.parquet", $"{_run}/b.parquet");
        }
        catch (RequestFailedException ex)
        {
            failure = ex;
        }

        var source = await client.ReadTextAsync($"{_run}/a.parquet");
        var destination = await client.ReadTextAsync($"{_run}/b.parquet");
        output.WriteLine($"T6 MOVE-EXISTENTE: error={(failure is null ? "ninguno" : $"{failure.Status} {failure.ErrorCode}")} origen={source ?? "(no existe)"} destino={destination}");

        if (failure is null)
        {
            Assert.Null(source);
            Assert.Equal("A", destination);
        }
        else
        {
            Assert.Equal("A", source);
            Assert.Equal("B", destination);
        }
    }

    // ---- Parquet ----

    [AdlsLiveFact]
    public async Task Parquet_upload_open_count_properties_exists_and_delete()
    {
        if (!Enabled())
        {
            return;
        }

        var client = Client();
        var path = $"{_run}/p1/account.parquet";
        await client.UploadParquetAsync(path, new MemoryStream([9]));
        var bytes = await ParquetBytesAsync(3);
        var content = new MemoryStream(bytes) { Position = bytes.Length };

        await client.UploadParquetAsync(path, content);

        await using (var stream = await client.OpenParquetReadAsync(path))
        {
            Assert.True(stream.CanSeek);
            Assert.Equal(0, stream.Position);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy);
            Assert.Equal(bytes, copy.ToArray());
        }

        Assert.Equal(3, await client.CountParquetRowsAsync(path));
        var properties = await client.GetParquetPropertiesAsync(path);
        Assert.NotNull(properties);
        Assert.Equal(bytes.Length, properties.Length);
        Assert.False(string.IsNullOrWhiteSpace(properties.ETag));
        Assert.True(await client.ParquetExistsAsync(path));

        await client.DeleteParquetAsync(path);
        await client.DeleteParquetAsync(path);

        Assert.False(await client.ParquetExistsAsync(path));
        Assert.Null(await client.ReadTextAsync(path));
        var missing = await Assert.ThrowsAsync<RequestFailedException>(() => client.GetParquetPropertiesAsync(path));
        output.WriteLine($"T6 PROPIEDADES-SIN-FICHERO: {missing.Status} {missing.ErrorCode}");
    }

    [AdlsLiveFact]
    public async Task Lists_only_parquet_files_under_the_prefix_and_nothing_when_it_does_not_exist()
    {
        if (!Enabled())
        {
            return;
        }

        await PutAsync($"{_run}/p1/account.parquet", "12345");
        await PutAsync($"{_run}/p1/account.schema.json", "{}");
        await PutAsync($"{_run}/p1/versions/account/V2.PARQUET", "1");
        await PutAsync($"{_run}/p1/versions/account/v1.parquet", "123");
        await PutAsync($"{_run}/p2/contact.parquet", "x");
        await Lake().GetDirectoryClient($"{_run}/p1/folder.parquet").CreateIfNotExistsAsync();
        var client = Client();

        var artifacts = await client.ListParquetAsync($"{_run}/p1");

        Assert.Equal(
            [($"{_run}/p1/account.parquet", 5L), ($"{_run}/p1/versions/account/V2.PARQUET", 1L), ($"{_run}/p1/versions/account/v1.parquet", 3L)],
            artifacts.Select(a => (a.Path, a.SizeBytes)));
        Assert.All(artifacts, a => Assert.True(a.LastModified > DateTimeOffset.UtcNow.AddHours(-1)));
        Assert.Empty(await client.ListParquetAsync($"{_run}/missing"));
    }

    // ---- Versiones: la secuencia real de renames de publicar y restaurar ----

    [AdlsLiveFact]
    public async Task Publishing_twice_and_restoring_the_first_version()
    {
        if (!Enabled())
        {
            return;
        }

        var client = Client();
        var pipeline = _run;
        var current = IngestManifestStore.GetConsolidatedBlobPath(pipeline, "account");
        var local = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(local, await ParquetBytesAsync(2));
            await ParquetVersions.PublishAsync(client, pipeline, "account", local, 2, "{}", new ParquetVersion(), DateTimeOffset.UtcNow);
            await File.WriteAllBytesAsync(local, await ParquetBytesAsync(3));
            await ParquetVersions.PublishAsync(client, pipeline, "account", local, 3, "{}", new ParquetVersion(), DateTimeOffset.UtcNow);
        }
        finally
        {
            File.Delete(local);
        }

        Assert.Equal(3, await client.CountParquetRowsAsync(current));
        Assert.False(await client.ParquetExistsAsync(current + ".uploading"));
        var versions = await client.ListParquetAsync(ParquetVersions.EntityPrefix(pipeline, "account"));
        var first = Assert.Single(versions);

        // Como ParquetArtifactService: archiva el vigente y luego saca la versión elegida.
        await ParquetVersions.ArchiveCurrentAsync(client, pipeline, "account", new ParquetVersion(), DateTimeOffset.UtcNow);
        await ParquetVersions.TakeAsync(client, pipeline, "account", Path.GetFileNameWithoutExtension(first.Path));

        Assert.Equal(2, await client.CountParquetRowsAsync(current));
        var remaining = await client.ListParquetAsync(ParquetVersions.EntityPrefix(pipeline, "account"));
        Assert.Equal(3, await client.CountParquetRowsAsync(Assert.Single(remaining).Path));
    }

    // ---- Origen: estructura de Synapse Link sembrada en la raíz del container ----

    private static string Model(params (string Entity, string[] Files)[] entities) =>
        JsonSerializer.Serialize(new
        {
            name = "cdm",
            entities = entities.Select(e => e.Files.Length == 0
                ? (object)new { name = e.Entity }
                : new
                {
                    name = e.Entity,
                    partitions = e.Files.Select(f => new { name = f, location = $"https://{Account}.dfs.core.windows.net/{Container}/{Snapshot}/{e.Entity}/{f}" }).ToArray(),
                }).ToArray(),
        });

    [AdlsLiveFact]
    public async Task Source_side_reads_listings_validation_and_snapshot_deletion()
    {
        if (!Enabled())
        {
            return;
        }

        var client = Client();
        await Lake().GetDirectoryClient(Snapshot).DeleteIfExistsAsync(); // restos de una ejecución anterior
        await PutAsync("Changelog/changelog.info", $"  {Snapshot} \r\nlater line");
        await PutAsync($"{CdmFolder}/account-model.json",
            """{ "entities": [ { "name": "account", "attributes": [ { "name": "accountnumber", "dataType": "string" } ] } ] }""");
        await PutAsync($"{OtherSnapshot}/contact/1.csv", "c");
        await PutAsync($"{Snapshot}/account/b.csv", "3\n4");
        await PutAsync($"{Snapshot}/account/B.CSV", "1\r\n2\r\n");
        await PutAsync($"{Snapshot}/account/b.csv.lck", "lock");
        await PutAsync($"{Snapshot}/account/nested/c.csv", "nested");
        await PutAsync($"{Snapshot}/Zeta/1.csv", "z");
        await PutAsync($"{Snapshot}/OptionsetMetadata/GlobalOptionsetMetadata.csv", "a,b\n1,2\n");
        await PutAsync($"{Snapshot}/{CdmFolder}/contact-model.json", "{}");
        await PutAsync($"{Snapshot}/{CdmFolder}/Account-MODEL.JSON", "{}");
        await PutAsync($"{Snapshot}/{CdmFolder}/notes.txt", "x");
        await PutAsync($"{Snapshot}/EntitySyncFailure/1.csv", "x");
        await PutAsync($"{Snapshot}/_temp/1.csv", "x");
        await PutAsync("2026-01-03T00.00.00Z", "a file named like a snapshot");
        await PutAsync("2026-01-04/account/1.csv", "not a snapshot name");
        await Lake().GetDirectoryClient("2026-01-05T00.00.00Z").CreateIfNotExistsAsync();

        Assert.Equal(Snapshot, await client.GetSettledSnapshotAsync());
        Assert.NotNull(await client.GetChangelogLastModifiedAsync());
        Assert.Equal([Snapshot, OtherSnapshot, "2026-01-05T00.00.00Z"], await client.ListSnapshotFoldersAsync());
        Assert.Equal(["account", "Zeta"], await client.ListEntitiesAsync(Snapshot));
        Assert.Equal(["contact"], await client.ListEntitiesAsync($"{OtherSnapshot}/"));
        Assert.Equal(["Account", "contact"], await client.ListSchemaEntitiesAsync(Snapshot));
        Assert.Equal(["account"], await client.ListSchemaEntitiesAsync(null));
        Assert.Empty(await client.ListSchemaEntitiesAsync(OtherSnapshot));
        Assert.Equal("a,b\n1,2\n", await client.ReadGlobalOptionsetMetadataCsvAsync($"{Snapshot}/"));
        Assert.Null(await client.ReadGlobalOptionsetMetadataCsvAsync(OtherSnapshot));
        var schema = await client.GetEntitySchemaAsync("account", Snapshot, Snapshot);
        Assert.Contains(schema.Attributes, a => a.Name == "accountnumber");

        var lines = new List<string>();
        await foreach (var line in client.StreamEntityCsvLinesAsync(Snapshot, "account"))
        {
            lines.Add(line);
        }

        Assert.Equal(["1", "2", "3", "4"], lines);

        // Validación: sin model.json, completo, CSV vacío, CSV que falta; y carpeta vacía.
        var withoutModel = await client.ValidateSnapshotAsync(Snapshot);
        Assert.False(withoutModel.IsComplete);
        Assert.Null(withoutModel.IncompleteEntity);
        await PutAsync($"{Snapshot}/model.json", Model(("account", ["b.csv"]), ("Zeta", [])));
        var complete = await client.ValidateSnapshotAsync(Snapshot);
        Assert.True(complete.IsComplete, complete.Reason);
        Assert.True((await client.ValidateSnapshotAsync("2026-01-05T00.00.00Z")).IsComplete);
        await PutAsync($"{Snapshot}/account/b.csv", "");
        var empty = await client.ValidateSnapshotAsync(Snapshot);
        Assert.False(empty.IsComplete);
        Assert.Equal("account", empty.IncompleteEntity);
        await Lake().GetFileClient($"{Snapshot}/account/b.csv").DeleteAsync();
        var missing = await client.ValidateSnapshotAsync($"{Snapshot}/");
        Assert.False(missing.IsComplete);
        Assert.Equal("account", missing.IncompleteEntity);

        // Borrado de snapshot: se rechaza lo que no es carpeta de snapshot y se borra solo esa carpeta.
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteSnapshotFolderAsync("Changelog"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.DeleteSnapshotFolderAsync($"{Snapshot}/account"));
        await client.DeleteSnapshotFolderAsync($" {Snapshot}/ ");
        await client.DeleteSnapshotFolderAsync(Snapshot);

        Assert.Equal([OtherSnapshot, "2026-01-05T00.00.00Z"], await client.ListSnapshotFoldersAsync());
        Assert.True(await ExistsAsync($"{OtherSnapshot}/contact/1.csv"));
        Assert.True(await ExistsAsync("Changelog/changelog.info"));
        Assert.True(await ExistsAsync($"{CdmFolder}/account-model.json"));
    }
}
