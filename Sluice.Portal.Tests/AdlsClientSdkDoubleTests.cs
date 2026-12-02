using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// T6: la lógica propia de AdlsClient (qué contenedor toca cada operación, filtros y orden de los
// listados, 404 → vacío, guardas) sobre dobles en memoria de los clientes del SDK de Azure, que están
// hechos para heredarse en tests. No es ADLS: lo que haga una cuenta real (p. ej. renombrar sobre un
// destino que ya existe) sigue sin confirmar, y aquí no se prueba el doble.
public sealed class AdlsClientSdkDoubleTests
{
    private const string Source = "synapse";
    private const string Parquet = "parquet";
    private const string Snapshot = "2026-01-01T00.00.00Z";
    private const string OtherSnapshot = "2026-01-02T00.00.00Z";
    private const string CdmFolder = "Microsoft.Athena.TrickleFeedService";

    private readonly FakeLake _lake = new();

    private AdlsClient Client(string? parquetContainer = Parquet) =>
        new(_lake, new AdlsConnectionSettings("acct", Source, "tenant", "client", "secret", parquetContainer));

    private FakeContainer Src => _lake.Container(Source);

    private FakeContainer Pq => _lake.Container(Parquet);

    // ---- Contenedor de cada operación ----

    [Fact]
    public async Task Source_reads_use_the_source_container_and_parquet_operations_the_parquet_one()
    {
        Src.Put("Changelog/changelog.info", Snapshot);
        Pq.Put("Changelog/changelog.info", "2030-01-01T00.00.00Z");
        Src.Put("p1/account.schema.json", "source side");
        var client = Client();

        Assert.Equal(Snapshot, await client.GetSettledSnapshotAsync());
        Assert.Null(await client.ReadTextAsync("p1/account.schema.json"));
        Assert.False(await client.ParquetExistsAsync("p1/account.schema.json"));

        await client.UploadTextAsync("p1/account.schema.json", "{}");
        await client.UploadParquetAsync("p1/account.parquet", new MemoryStream([1, 2, 3]));

        Assert.Equal("{}", await client.ReadTextAsync("p1/account.schema.json"));
        Assert.True(await client.ParquetExistsAsync("p1/account.parquet"));
        Assert.Equal(["Changelog/changelog.info", "p1/account.schema.json"], Src.Paths());
        Assert.Equal("source side", Encoding.UTF8.GetString(Src.Files["p1/account.schema.json"]));

        await client.DeleteParquetAsync("p1/account.schema.json");
        Assert.Equal(["Changelog/changelog.info", "p1/account.parquet"], Pq.Paths());
        Assert.Equal(2, Src.Files.Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Without_a_parquet_container_parquet_operations_fail_and_the_source_still_works(string? parquetContainer)
    {
        Src.Put("Changelog/changelog.info", Snapshot);
        var client = Client(parquetContainer);

        Assert.Equal(Snapshot, await client.GetSettledSnapshotAsync());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListParquetAsync("p1"));
        Assert.Contains("parquet_container", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.UploadTextAsync("p1/a.json", "{}"));
        Assert.Equal(["Changelog/changelog.info"], Src.Paths());
    }

    // ---- Borrado de carpetas de snapshot (retención) ----

    [Fact]
    public async Task Deleting_a_snapshot_removes_that_folder_from_the_source_container_only()
    {
        Src.Put($"{Snapshot}/account/1.csv", "a");
        Src.Put($"{OtherSnapshot}/account/1.csv", "b");
        Pq.Put($"{Snapshot}/account/1.csv", "parquet side");

        await Client().DeleteSnapshotFolderAsync($" {Snapshot}/ ");

        Assert.Equal([$"rmdir {Snapshot} recursive=True"], Src.Calls);
        Assert.Equal([$"{OtherSnapshot}/account/1.csv"], Src.Paths());
        Assert.Equal([$"{Snapshot}/account/1.csv"], Pq.Paths());
        Assert.Empty(Pq.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("Changelog")]
    [InlineData("account")]
    [InlineData("Microsoft.Athena.TrickleFeedService")]
    [InlineData("2026-01-01")]
    [InlineData("2026-01-01T00.00.00Z/account")]
    [InlineData("../2026-01-01T00.00.00Z")]
    [InlineData("x/2026-01-01T00.00.00Z")]
    public async Task Deleting_anything_that_is_not_a_snapshot_folder_is_rejected_before_reaching_the_lake(string folder)
    {
        Src.Put($"{Snapshot}/account/1.csv", "a");

        await Assert.ThrowsAsync<ArgumentException>(() => Client().DeleteSnapshotFolderAsync(folder));

        Assert.Empty(Src.Calls);
        Assert.Single(Src.Files);
    }

    // ---- Listados del origen ----

    [Fact]
    public async Task Lists_snapshot_folders_and_entities_skipping_files_and_system_folders()
    {
        Src.Put("Changelog/changelog.info", Snapshot);
        Src.Put($"{CdmFolder}/account-model.json", "{}");
        Src.Put($"{OtherSnapshot}/contact/1.csv", "c");
        Src.Put($"{Snapshot}/account/1.csv", "a");
        Src.Put($"{Snapshot}/Zeta/1.csv", "z");
        Src.Put($"{Snapshot}/OptionsetMetadata/GlobalOptionsetMetadata.csv", "x");
        Src.Put($"{Snapshot}/{CdmFolder}/account-model.json", "{}");
        Src.Put($"{Snapshot}/EntitySyncFailure/1.csv", "x");
        Src.Put($"{Snapshot}/_temp/1.csv", "x");
        Src.Put($"{Snapshot}/model.json", "{}");
        Src.Put("2026-01-03T00.00.00Z", "a file named like a snapshot");
        Src.Put("2026-01-04/account/1.csv", "not a snapshot name");
        var client = Client();

        Assert.Equal([Snapshot, OtherSnapshot], await client.ListSnapshotFoldersAsync());
        Assert.Equal(["account", "Zeta"], await client.ListEntitiesAsync(Snapshot));
        Assert.Equal(["contact"], await client.ListEntitiesAsync($"{OtherSnapshot}/"));
    }

    [Fact]
    public async Task Lists_schema_entities_from_the_cdm_folder_of_a_snapshot_or_of_the_root()
    {
        Src.Put($"{CdmFolder}/root-model.json", "{}");
        Src.Put($"{Snapshot}/{CdmFolder}/contact-model.json", "{}");
        Src.Put($"{Snapshot}/{CdmFolder}/Account-MODEL.JSON", "{}");
        Src.Put($"{Snapshot}/{CdmFolder}/notes.txt", "x");
        Src.Put($"{Snapshot}/{CdmFolder}/nested/other-model.json", "{}");
        Src.Put($"{OtherSnapshot}/account/1.csv", "a");
        var client = Client();

        Assert.Equal(["Account", "contact"], await client.ListSchemaEntitiesAsync(Snapshot));
        Assert.Equal(["root"], await client.ListSchemaEntitiesAsync(null));
        Assert.Empty(await client.ListSchemaEntitiesAsync(OtherSnapshot));
    }

    [Fact]
    public async Task Streams_only_the_csv_files_of_the_entity_in_ordinal_order()
    {
        Src.Put($"{Snapshot}/account/b.csv", "3\n4");
        Src.Put($"{Snapshot}/account/B.CSV", "1\r\n2\r\n");
        Src.Put($"{Snapshot}/account/b.csv.lck", "lock");
        Src.Put($"{Snapshot}/account/nested/c.csv", "nested");
        Src.Put($"{Snapshot}/accounts/a.csv", "other entity");
        Src.Put($"{OtherSnapshot}/account/a.csv", "other snapshot");

        var lines = new List<string>();
        await foreach (var line in Client().StreamEntityCsvLinesAsync(Snapshot, "account"))
        {
            lines.Add(line);
        }

        Assert.Equal(["1", "2", "3", "4"], lines);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   \n2026-01-01T00.00.00Z", null)]
    [InlineData("  2026-01-01T00.00.00Z \r\nlater line", "2026-01-01T00.00.00Z")]
    public async Task The_settled_snapshot_is_the_trimmed_first_line_of_the_changelog(string? content, string? expected)
    {
        if (content is not null)
        {
            Src.Put("Changelog/changelog.info", content);
        }

        Assert.Equal(expected, await Client().GetSettledSnapshotAsync());
        Assert.Equal(content is null ? (DateTimeOffset?)null : Src.Modified, await Client().GetChangelogLastModifiedAsync());
    }

    [Fact]
    public async Task Reads_the_global_optionset_csv_of_the_snapshot_or_null_when_it_is_not_exported()
    {
        Src.Put($"{Snapshot}/OptionsetMetadata/GlobalOptionsetMetadata.csv", "a,b\n1,2\n");
        Src.Put($"{OtherSnapshot}/OptionsetMetadata/StateMetadata.csv", "x");
        var client = Client();

        Assert.Equal("a,b\n1,2\n", await client.ReadGlobalOptionsetMetadataCsvAsync($"{Snapshot}/"));
        Assert.Null(await client.ReadGlobalOptionsetMetadataCsvAsync(OtherSnapshot));
    }

    [Fact]
    public async Task The_entity_schema_falls_back_to_the_root_cdm_folder_when_no_snapshot_has_it()
    {
        Src.Put($"{Snapshot}/account/1.csv", "a");
        Src.Put($"{CdmFolder}/account-model.json",
            """{ "entities": [ { "name": "account", "attributes": [ { "name": "accountnumber", "dataType": "string" } ] } ] }""");
        var client = Client();

        var schema = await client.GetEntitySchemaAsync("account", Snapshot, Snapshot);

        Assert.Contains(schema.Attributes, a => a.Name == "accountnumber");
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetEntitySchemaAsync("contact", Snapshot, Snapshot));
    }

    // ---- Completitud de un snapshot ----

    private void PutModel(params (string Entity, string[] Files)[] entities) =>
        Src.Put($"{Snapshot}/model.json", JsonSerializer.Serialize(new
        {
            name = "cdm",
            entities = entities.Select(e => e.Files.Length == 0
                ? (object)new { name = e.Entity }
                : new
                {
                    name = e.Entity,
                    partitions = e.Files.Select(f => new { name = f, location = $"https://acct.dfs.core.windows.net/{Source}/{Snapshot}/{e.Entity}/{f}" }).ToArray(),
                }).ToArray(),
        }));

    [Fact]
    public async Task A_snapshot_is_validated_against_the_file_sizes_of_its_own_folder()
    {
        PutModel(("account", ["1.csv"]), ("contact", []));
        Src.Put($"{Snapshot}/account/1.csv", "a\n");
        Src.Put($"{Snapshot}/account/1.csv.lck", "");
        Src.Put($"{OtherSnapshot}/account/1.csv", "");
        Src.EmptyDirectories.Add("2026-01-03T00.00.00Z");
        var client = Client();

        var complete = await client.ValidateSnapshotAsync(Snapshot);
        Assert.True(complete.IsComplete, complete.Reason);
        Assert.True((await client.ValidateSnapshotAsync("2026-01-03T00.00.00Z")).IsComplete);

        Src.Put($"{Snapshot}/account/1.csv", "");
        var empty = await client.ValidateSnapshotAsync(Snapshot);
        Assert.False(empty.IsComplete);
        Assert.Equal("account", empty.IncompleteEntity);

        Src.Files.Remove($"{Snapshot}/account/1.csv");
        var missing = await client.ValidateSnapshotAsync($"{Snapshot}/");
        Assert.False(missing.IsComplete);
        Assert.Equal("account", missing.IncompleteEntity);
    }

    [Fact]
    public async Task Validation_downloads_no_file_but_the_model_json_and_not_even_that_when_it_is_missing()
    {
        Src.Put($"{Snapshot}/account/1.csv", "a\n");
        var client = Client();

        var withoutModel = await client.ValidateSnapshotAsync(Snapshot);
        Assert.False(withoutModel.IsComplete);
        Assert.Null(withoutModel.IncompleteEntity);
        Assert.DoesNotContain(Src.Calls, c => c.StartsWith("read ", StringComparison.Ordinal));

        PutModel(("account", ["1.csv"]));
        var complete = await client.ValidateSnapshotAsync(Snapshot);
        Assert.True(complete.IsComplete, complete.Reason);
        Assert.Equal([$"read {Snapshot}/model.json"], Src.Calls.Where(c => c.StartsWith("read ", StringComparison.Ordinal)));
    }

    // ---- Parquet ----

    [Fact]
    public async Task Lists_only_parquet_files_under_the_prefix_and_nothing_when_it_does_not_exist()
    {
        Pq.Put("p1/account.parquet", "12345");
        Pq.Put("p1/account.schema.json", "{}");
        Pq.Put("p1/versions/account/V2.PARQUET", "1");
        Pq.Put("p1/versions/account/v1.parquet", "123");
        Pq.Put("p2/contact.parquet", "x");
        Pq.EmptyDirectories.Add("p1/folder.parquet");
        Src.Put("p1/source.parquet", "source side");
        var client = Client();

        var artifacts = await client.ListParquetAsync("p1");

        Assert.Equal(
            [("p1/account.parquet", 5L), ("p1/versions/account/V2.PARQUET", 1L), ("p1/versions/account/v1.parquet", 3L)],
            artifacts.Select(a => (a.Path, a.SizeBytes)));
        Assert.All(artifacts, a => Assert.Equal(Pq.Modified, a.LastModified));
        Assert.Empty(await client.ListParquetAsync("missing"));
    }

    [Fact]
    public async Task Moving_creates_the_parent_folder_first_and_renames_inside_the_parquet_container()
    {
        Pq.Put("p1/account.parquet", "data");
        Src.Put("p1/account.parquet", "source side");
        var client = Client();

        await client.MoveAsync("p1/account.parquet", "p1/versions/account/v1.parquet");

        Assert.Equal(["mkdir p1/versions/account", "rename p1/account.parquet -> p1/versions/account/v1.parquet"], Pq.Calls);
        Assert.Equal(["p1/versions/account/v1.parquet"], Pq.Paths());

        Pq.Calls.Clear();
        await client.MoveAsync("p1/versions/account/v1.parquet", "root.parquet");

        Assert.Equal(["rename p1/versions/account/v1.parquet -> root.parquet"], Pq.Calls);
        Assert.Equal(["root.parquet"], Pq.Paths());
        Assert.Empty(Src.Calls);
        Assert.Equal(["p1/account.parquet"], Src.Paths());
    }

    [Fact]
    public async Task Uploading_a_parquet_sends_the_whole_stream_and_overwrites()
    {
        Pq.Files["p1/account.parquet"] = [9];
        var content = new MemoryStream([1, 2, 3]);
        content.Position = content.Length;

        await Client().UploadParquetAsync("p1/account.parquet", content);

        Assert.Equal([1, 2, 3], Pq.Files["p1/account.parquet"]);
        Assert.Equal(["upload p1/account.parquet overwrite=True"], Pq.Calls);
    }

    [Fact]
    public async Task Opening_a_parquet_gives_a_seekable_copy_and_closes_the_download()
    {
        Pq.Files["p1/account.parquet"] = [1, 2, 3, 4];

        await using var stream = await Client().OpenParquetReadAsync("p1/account.parquet");

        Assert.True(stream.CanSeek);
        Assert.Equal(0, stream.Position);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);
        Assert.Equal([1, 2, 3, 4], copy.ToArray());
        Assert.False(Pq.LastDownload!.CanRead);
    }

    [Fact]
    public async Task Counting_rows_opens_the_file_by_ranges_instead_of_downloading_it()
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
        await ParquetMaterializer.WriteToStreamAsync(parquet, schema, Enumerable.Range(0, 3)
            .Select(i => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["Name"] = $"n{i}" })
            .ToArray());
        Pq.Files["p1/account.parquet"] = parquet.ToArray();

        Assert.Equal(3, await Client().CountParquetRowsAsync("p1/account.parquet"));
        Assert.Equal(["openread p1/account.parquet"], Pq.Calls);
    }

    [Fact]
    public async Task Parquet_properties_carry_the_etag_and_the_length_from_a_metadata_request()
    {
        Pq.Files["p1/account.parquet"] = [1, 2, 3, 4, 5];

        var properties = await Client().GetParquetPropertiesAsync("p1/account.parquet");

        Assert.Equal(new ParquetFileProperties(FakeFile.TagOf("p1/account.parquet").ToString(), 5), properties);
        Assert.Equal(["properties p1/account.parquet"], Pq.Calls);
    }

    // ---- Dobles en memoria de los clientes del SDK (un diccionario de ficheros por contenedor) ----

    internal sealed class FakeLake : DataLakeServiceClient
    {
        private readonly Dictionary<string, FakeContainer> _containers = new(StringComparer.Ordinal);

        public FakeContainer Container(string name) =>
            _containers.TryGetValue(name, out var container) ? container : _containers[name] = new FakeContainer();

        public override DataLakeFileSystemClient GetFileSystemClient(string fileSystemName) => Container(fileSystemName);
    }

    internal sealed class FakeContainer : DataLakeFileSystemClient
    {
        public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

        // Carpetas sin ficheros; las demás son los prefijos de las rutas de Files.
        public HashSet<string> EmptyDirectories { get; } = new(StringComparer.Ordinal);

        // Lo que AdlsClient pidió a este contenedor, en orden (sin las comprobaciones de existencia).
        public List<string> Calls { get; } = [];

        public DateTimeOffset Modified { get; } = new(2026, 1, 5, 10, 0, 0, TimeSpan.Zero);

        public Stream? LastDownload { get; set; }

        public void Put(string path, string content) => Files[path] = Encoding.UTF8.GetBytes(content);

        public List<string> Paths() => Files.Keys.Order(StringComparer.Ordinal).ToList();

        public override DataLakeFileClient GetFileClient(string fileName) => new FakeFile(this, fileName);

        public override DataLakeDirectoryClient GetDirectoryClient(string directoryName) => new FakeDirectory(this, directoryName);

        public override AsyncPageable<PathItem> GetPathsAsync(string? path, bool recursive, bool userPrincipalName, CancellationToken cancellationToken)
        {
            Calls.Add($"list {path} recursive={recursive}");
            return AsyncPageable<PathItem>.FromPages(Pages(path?.Trim('/') ?? "", recursive));
        }

        // Como el servicio: rutas completas desde la raíz del contenedor, solo los hijos directos si no
        // es recursivo, y 404 al enumerar una carpeta que no existe. En orden inverso a propósito: el
        // orden de los resultados lo tiene que poner AdlsClient.
        private IEnumerable<Page<PathItem>> Pages(string directory, bool recursive)
        {
            var directories = Files.Keys.SelectMany(Ancestors)
                .Concat(EmptyDirectories.SelectMany(d => Ancestors(d).Append(d)))
                .ToHashSet(StringComparer.Ordinal);
            if (directory.Length > 0 && !directories.Contains(directory))
            {
                throw new RequestFailedException(404, "PathNotFound");
            }

            var parentSlash = directory.Length == 0 ? -1 : directory.Length;
            bool Listed(string path) =>
                (directory.Length == 0 || path.StartsWith(directory + "/", StringComparison.Ordinal))
                && (recursive || path.LastIndexOf('/') == parentSlash);

            var items = directories.Where(Listed).Select(d => Item(d, true, 0))
                .Concat(Files.Where(f => Listed(f.Key)).Select(f => Item(f.Key, null, f.Value.Length)))
                .OrderByDescending(i => i.Name, StringComparer.Ordinal)
                .ToList();
            yield return Page<PathItem>.FromValues(items, null, null!);
        }

        private PathItem Item(string path, bool? isDirectory, long length) =>
            DataLakeModelFactory.PathItem(path, isDirectory, Modified, FakeFile.TagOf(path), length, "owner", "group", "rw-r-----");

        private static IEnumerable<string> Ancestors(string path)
        {
            for (var at = path.IndexOf('/'); at >= 0; at = path.IndexOf('/', at + 1))
            {
                yield return path[..at];
            }
        }
    }

    internal sealed class FakeFile(FakeContainer container, string path) : DataLakeFileClient
    {
        public static ETag TagOf(string path) => new($"\"etag-{path}\"");

        private byte[] Bytes() =>
            container.Files.TryGetValue(path, out var bytes) ? bytes : throw new RequestFailedException(404, "PathNotFound");

        public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(container.Files.ContainsKey(path), null!));

        // El contenido llega como un stream de red: sin seek.
        public override Task<Response<FileDownloadInfo>> ReadAsync(CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"read {path}");
            var bytes = Bytes();
            container.LastDownload = new ForwardOnlyStream(bytes);
            return Task.FromResult(Response.FromValue(
                DataLakeModelFactory.FileDownloadInfo(bytes.Length, container.LastDownload, null, null), null!));
        }

        public override Task<Stream> OpenReadAsync(DataLakeOpenReadOptions options, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"openread {path}");
            return Task.FromResult<Stream>(new MemoryStream(Bytes()));
        }

        public override async Task<Response<PathInfo>> UploadAsync(Stream content, bool overwrite = false, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"upload {path} overwrite={overwrite}");
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            container.Files[path] = buffer.ToArray();
            return Response.FromValue(DataLakeModelFactory.PathInfo(TagOf(path), container.Modified), null!);
        }

        public override Task<Response<PathProperties>> GetPropertiesAsync(DataLakeRequestConditions? conditions = default, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"properties {path}");
            var properties = DataLakeModelFactory.PathProperties(
                container.Modified, container.Modified, new Dictionary<string, string>(), default, null, null, null, null, default, false,
                default, default, default, Bytes().Length, "application/octet-stream", TagOf(path), null, null, null, null, null,
                "bytes", true, null, null, null, default);
            return Task.FromResult(Response.FromValue(properties, null!));
        }

        public override Task<Response<bool>> DeleteIfExistsAsync(DataLakeRequestConditions? conditions = default, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"delete {path}");
            return Task.FromResult(Response.FromValue(container.Files.Remove(path), null!));
        }

        public override Task<Response<DataLakeFileClient>> RenameAsync(
            string destinationPath, string? destinationFileSystem = default, DataLakeRequestConditions? sourceConditions = default,
            DataLakeRequestConditions? destinationConditions = default, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"rename {path} -> {destinationPath}");
            var bytes = Bytes();
            container.Files.Remove(path);
            container.Files[destinationPath] = bytes;
            return Task.FromResult(Response.FromValue<DataLakeFileClient>(new FakeFile(container, destinationPath), null!));
        }
    }

    internal sealed class FakeDirectory(FakeContainer container, string path) : DataLakeDirectoryClient
    {
        public override Task<Response<PathInfo>> CreateIfNotExistsAsync(DataLakePathCreateOptions? options = default, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"mkdir {path}");
            container.EmptyDirectories.Add(path);
            return Task.FromResult(Response.FromValue(DataLakeModelFactory.PathInfo(FakeFile.TagOf(path), container.Modified), null!));
        }

        public override Task<Response<bool>> DeleteIfExistsAsync(bool? recursive = default, DataLakeRequestConditions? conditions = default, CancellationToken cancellationToken = default)
        {
            container.Calls.Add($"rmdir {path} recursive={recursive}");
            var inside = container.Files.Keys.Where(f => f.StartsWith(path + "/", StringComparison.Ordinal)).ToList();
            foreach (var file in inside)
            {
                container.Files.Remove(file);
            }

            var removedEmpty = container.EmptyDirectories.RemoveWhere(d => d == path || d.StartsWith(path + "/", StringComparison.Ordinal));
            return Task.FromResult(Response.FromValue(inside.Count > 0 || removedEmpty > 0, null!));
        }
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
