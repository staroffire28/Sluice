using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Tests.Fakes;
using Xunit.Abstractions;

namespace Sluice.Portal.Tests;

// R7: con el parquet en ADLS, la etapa SQL (carga inicial, Force, recarga, re-sync) y la comparación
// de valores bajaban el consolidado entero aunque el ingest acabara de dejar la copia local validada
// (ConsolidatedCache). Aquí corren las etapas de verdad por la API, contra el SQL de pruebas, con un
// almacén que se comporta como ADLS (ETag y tamaño por HEAD) y cuenta las descargas completas (cada
// OpenParquetReadAsync baja el blob entero) y sus bytes, por etapa.
public sealed class ConsolidatedReadCacheStagesTests : IDisposable
{
    private const string Schema = "dbo";
    private const string ApiKey = "r7-cache-key";

    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    private readonly ITestOutputHelper _output;
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _tables = [];
    private MeteredFactory? _factory;

    public ConsolidatedReadCacheStagesTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        _factory?.Dispose();
        if (Environment.GetEnvironmentVariable(SqlFactAttribute.Variable) is { Length: > 0 } connStr)
        {
            try
            {
                using var conn = new SqlConnection(connStr);
                conn.Open();
                foreach (var table in _tables)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = $"DROP TABLE IF EXISTS [{Schema}].[{table}];";
                    cmd.ExecuteNonQuery();
                }
            }
            catch (SqlException)
            {
                // La base de datos es de esta ejecución y se borra al terminar.
            }
        }
    }

    // Medida por etapa, con la copia local válida (justo después de un ingest que publicó): carga
    // inicial, incremental (delta), Force (recarga desde el consolidado), re-sync de una tabla y
    // comparación de valores. Antes: una descarga completa del consolidado en la etapa SQL de la carga
    // inicial, de Force y del re-sync, y en la comparación de valores. Ahora ninguna: solo el HEAD.
    [SqlFact]
    public async Task With_a_valid_local_copy_no_stage_downloads_the_consolidated()
    {
        var cust = Table("cust");
        var (client, source, pipelineId) = await StartAsync([cust]);
        var consolidated = IngestManifestStore.GetConsolidatedBlobPath(pipelineId, cust);
        var meter = _factory!.Meter;
        var phases = new List<(string Name, List<(string Stage, string Path, long Bytes)> Opens, List<(string Stage, string Path)> Heads)>();
        void Take(string name) => phases.Add((name, meter.TakeOpens(), meter.TakeHeads()));

        var rows = Enumerable.Range(0, 50).Select(i => new SourceRow(cust, SourceRow.IdOf(cust, i), $"cliente {i}", 100m + i)).ToList();
        source.Publish([.. rows]);
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run"));
        Take("Carga inicial");
        await AssertTableAsync(cust, rows);

        rows[1] = rows[1] with { Name = "cliente 1 cambiado" };
        source.Publish(rows[1]);
        var incremental = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");
        AssertOk(incremental);
        Assert.Contains(incremental.Events, e => e.MessageKey == "Event.Sql.EntityMergedDelta");
        Take("Incremental (delta)");
        await AssertTableAsync(cust, rows);

        // Force es la recarga desde el consolidado (sin ingest): MERGE de la tabla entera.
        await ExecAsync($"UPDATE [{Schema}].[{cust}] SET [name] = 'tocado a mano' WHERE [Id] = '{rows[2].Id}';");
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run?type=Force"));
        Take("Force (recarga desde parquet)");
        await AssertTableAsync(cust, rows);

        await ExecAsync($"UPDATE [{Schema}].[{cust}] SET [name] = 'tocado a mano' WHERE [Id] = '{rows[3].Id}';");
        await ResyncAsync(client, pipelineId, cust);
        Take("Re-sync tabla");
        await AssertTableAsync(cust, rows);

        var compare = await RunAsync(client, $"/api/pipelines/{pipelineId}/compare-values?entity={cust}");
        AssertOk(compare);
        Assert.Equal(0L, ((JsonElement)compare.Summary["valueDifferences"]!).GetInt64());
        Take("Comparar valores");

        var length = new FileInfo(new ConsolidatedCache(_factory.DataDir).GetPath(pipelineId, cust)).Length;
        _output.WriteLine($"Consolidado de {cust}: {length:N0} bytes. Descargas completas (bytes) y HEAD del consolidado por etapa:");
        foreach (var (name, opens, heads) in phases)
        {
            var downloads = opens.Where(o => o.Path == consolidated).GroupBy(o => o.Stage)
                .Select(g => $"{g.Key} {g.Count()} ({g.Sum(o => o.Bytes):N0} B)");
            var head = heads.Where(h => h.Path == consolidated).GroupBy(h => h.Stage).Select(g => $"{g.Key} {g.Count()}");
            _output.WriteLine($"  {name}: descargas {string.Join(", ", downloads.DefaultIfEmpty("0"))}; HEAD {string.Join(", ", head.DefaultIfEmpty("0"))}");
        }

        foreach (var (name, opens, heads) in phases)
        {
            Assert.DoesNotContain(opens, o => o.Path == consolidated);
            if (name is not "Incremental (delta)")
            {
                // La etapa que lee el consolidado entero valida la copia con un HEAD.
                Assert.Contains(heads, h => h.Path == consolidated && (h.Stage.EndsWith("/Sql", StringComparison.Ordinal) || h.Stage.EndsWith("/Reconcile", StringComparison.Ordinal)));
            }
        }
    }

    // La copia local es de una versión anterior del consolidado (otro ETag y otros datos): el re-sync
    // la descarta, baja el remoto una vez, la sustituye y SQL queda con los datos del remoto.
    [SqlFact]
    public async Task A_stale_local_copy_is_replaced_and_sql_gets_the_remote_rows()
    {
        var cust = Table("cust");
        var (client, source, pipelineId, rows) = await LoadTwiceAsync(cust);
        var cache = new ConsolidatedCache(_factory!.DataDir).GetPath(pipelineId, cust);
        File.Copy(cache + ".old", cache, overwrite: true);
        File.Copy(cache + ".json.old", cache + ".json", overwrite: true);

        await ResyncAsync(client, pipelineId, cust);

        await AssertReloadedFromRemoteAsync(pipelineId, cust, rows);
    }

    // Copia cortada (el .json casa con el remoto pero el tamaño no): se descarta y se baja.
    [SqlFact]
    public async Task A_truncated_local_copy_is_discarded_and_sql_gets_the_remote_rows()
    {
        var cust = Table("cust");
        var (client, _, pipelineId, rows) = await LoadTwiceAsync(cust);
        var cache = new ConsolidatedCache(_factory!.DataDir).GetPath(pipelineId, cust);
        await using (var file = File.OpenWrite(cache))
        {
            file.SetLength(file.Length / 2);
        }

        await ResyncAsync(client, pipelineId, cust);

        await AssertReloadedFromRemoteAsync(pipelineId, cust, rows);
    }

    // La copia local no se puede escribir (aquí su temporal es una carpeta: como un disco lleno, sin
    // permisos u otro proceso con el fichero): el ingest del incremental baja el consolidado anterior a
    // staging, como antes de la caché, y la tabla se carga igual.
    [SqlFact]
    public async Task An_ingest_whose_local_copy_cannot_be_written_still_loads_the_table()
    {
        var cust = Table("cust");
        var (client, source, pipelineId) = await StartAsync([cust]);
        var consolidated = IngestManifestStore.GetConsolidatedBlobPath(pipelineId, cust);
        var rows = Enumerable.Range(0, 5).Select(i => new SourceRow(cust, SourceRow.IdOf(cust, i), $"cliente {i}", 100m + i)).ToList();
        source.Publish([.. rows]);
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run"));

        var cache = new ConsolidatedCache(_factory!.DataDir).GetPath(pipelineId, cust);
        File.Delete(cache + ".json");
        Directory.CreateDirectory(cache + ".tmp");
        _factory.Meter.TakeOpens();

        rows[1] = rows[1] with { Name = "cliente 1 cambiado" };
        source.Publish(rows[1]);
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run"));

        await AssertTableAsync(cust, rows);
        Assert.Contains(_factory.Meter.TakeOpens(), o => o.Path == consolidated);
    }

    // Carga inicial (la copia de entonces se guarda en .old) y un incremental que cambia una fila: el
    // consolidado remoto y la copia pasan a la versión nueva. Luego se estropea esa fila en SQL, así
    // el re-sync solo la arregla si lee el consolidado vigente.
    private async Task<(HttpClient Client, SynapseSource Source, string PipelineId, List<SourceRow> Rows)> LoadTwiceAsync(string entity)
    {
        var (client, source, pipelineId) = await StartAsync([entity]);
        var cache = new ConsolidatedCache(_factory!.DataDir).GetPath(pipelineId, entity);
        var rows = Enumerable.Range(0, 20).Select(i => new SourceRow(entity, SourceRow.IdOf(entity, i), $"cliente {i}", 100m + i)).ToList();
        source.Publish([.. rows]);
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run"));
        File.Copy(cache, cache + ".old");
        File.Copy(cache + ".json", cache + ".json.old");

        rows[1] = rows[1] with { Name = "cliente 1 cambiado", Amount = 999m };
        source.Publish(rows[1]);
        AssertOk(await RunAsync(client, $"/api/pipelines/{pipelineId}/run"));
        await ExecAsync($"UPDATE [{Schema}].[{entity}] SET [name] = 'tocado a mano' WHERE [Id] = '{rows[1].Id}';");
        _factory.Meter.TakeOpens();
        return (client, source, pipelineId, rows);
    }

    // Una sola descarga del consolidado, SQL con las filas del remoto y la copia igual al remoto.
    private async Task AssertReloadedFromRemoteAsync(string pipelineId, string entity, List<SourceRow> rows)
    {
        var consolidated = IngestManifestStore.GetConsolidatedBlobPath(pipelineId, entity);
        Assert.Single(_factory!.Meter.TakeOpens(), o => o.Path == consolidated);
        await AssertTableAsync(entity, rows);
        var remote = Path.Combine(_factory.LocalRoot, "parquet", consolidated);
        var cache = new ConsolidatedCache(_factory.DataDir).GetPath(pipelineId, entity);
        Assert.Equal(await File.ReadAllBytesAsync(remote), await File.ReadAllBytesAsync(cache));
        var stored = JsonSerializer.Deserialize<ParquetFileProperties>(await File.ReadAllTextAsync(cache + ".json"));
        Assert.Equal(new FileInfo(remote).Length, stored!.Length);
    }

    private async Task ResyncAsync(HttpClient client, string pipelineId, string entity)
    {
        var orchestration = _factory!.Services.GetRequiredService<IOrchestrationService>();
        var resync = await orchestration.ResyncTableAsync(AuditActor.Ui(), pipelineId, entity, ResyncMode.Reload);
        AssertOk(await WaitAsync(client, resync.Id));
    }

    // ---- Arranque ----

    private string Table(string name)
    {
        var table = $"r7{name}_{_suffix}";
        _tables.Add(table);
        return table;
    }

    private async Task<(HttpClient Client, SynapseSource Source, string PipelineId)> StartAsync(IReadOnlyList<string> entities)
    {
        var connectionString = SqlFactAttribute.RequireConnectionString();
        _factory = new MeteredFactory();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true });
        (await client.PostAsJsonAsync("/auth/login", new { Key = ApiKey })).EnsureSuccessStatusCode();

        var source = new SynapseSource(_factory.LocalRoot, "synapse", entities);
        var sourceId = $"r7-src-{_suffix}";
        var destinationId = $"r7-dst-{_suffix}";
        var pipelineId = $"r7-pipe-{_suffix}";
        await PostAsync(client, "/api/connections", new Connection
        {
            Id = sourceId,
            Name = "R7 origen local",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = "synapse", ["parquet_container"] = "parquet" },
        });
        await PostAsync(client, "/api/connections", new Connection
        {
            Id = destinationId,
            Name = "R7 SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = SqlTestConnections.Fields(connectionString),
        });
        await PostAsync(client, "/api/pipelines", new Pipeline
        {
            Id = pipelineId,
            Name = "R7 caché",
            SourceId = sourceId,
            DestinationId = destinationId,
            Enabled = false,
            DeleteMode = DeleteMode.Delete,
        });

        return (client, source, pipelineId);
    }

    private static async Task PostAsync<T>(HttpClient client, string url, T body)
    {
        var response = await client.PostAsJsonAsync(url, body);
        Assert.True(response.IsSuccessStatusCode, $"POST {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    private static async Task<Job> RunAsync(HttpClient client, string url)
    {
        var response = await client.PostAsync(url, null);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"POST {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        return await WaitAsync(client, (await response.Content.ReadFromJsonAsync<Job>())!.Id);
    }

    private static async Task<Job> WaitAsync(HttpClient client, string jobId)
    {
        var deadline = DateTime.UtcNow + JobTimeout;
        while (true)
        {
            var job = await client.GetFromJsonAsync<Job>($"/api/jobs/{jobId}");
            if (job?.FinishedAt is not null)
            {
                return job;
            }

            Assert.True(DateTime.UtcNow < deadline, $"El job {jobId} no terminó en {JobTimeout}.");
            await Task.Delay(250);
        }
    }

    private static void AssertOk(Job job)
    {
        var problems = job.Events.Where(e => e.Level != EventLevel.Info).Select(e => $"{e.Level}: {e.Message}").ToList();
        Assert.True(job.Status == JobStatus.Ok && problems.Count == 0,
            $"El job {job.Id} ({job.Type}) acabó {job.Status}: {string.Join(" | ", problems)}");
    }

    private static async Task AssertTableAsync(string table, IReadOnlyList<SourceRow> expected)
    {
        var actual = new Dictionary<Guid, (string? Name, decimal? Amount)>();
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT [Id], [name], [amount] FROM [{Schema}].[{table}];";
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                actual[reader.GetGuid(0)] = (reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDecimal(2));
            }
        }

        var want = expected.Where(r => !r.IsDelete).ToDictionary(r => r.Id, r => ((string?)r.Name, (decimal?)r.Amount));
        Assert.Equal(want.OrderBy(e => e.Key).ToList(), actual.OrderBy(e => e.Key).ToList());
    }

    private static async Task ExecAsync(string sql)
    {
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // ---- Origen, almacén medido y portal ----

    private sealed record SourceRow(string Entity, Guid Id, string Name, decimal Amount, bool IsDelete = false)
    {
        public static Guid IdOf(string entity, int index) =>
            new(MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{entity}:{index}")));
    }

    // Container de Synapse Link en una carpeta, como el de RealStagesPipelineIntegrationTests.
    private sealed class SynapseSource
    {
        private const string CdmFolder = "Microsoft.Athena.TrickleFeedService";

        private readonly string _root;
        private readonly IReadOnlyList<string> _entities;
        private DateTimeOffset _clock = new(DateTimeOffset.UtcNow.Date.AddDays(-1), TimeSpan.Zero);
        private long _version;

        public SynapseSource(string localRoot, string container, IReadOnlyList<string> entities)
        {
            _root = Path.Combine(localRoot, container);
            _entities = entities;
            foreach (var entity in entities)
            {
                var model = new
                {
                    definitions = new[]
                    {
                        new
                        {
                            entityName = entity,
                            hasAttributes = new[]
                            {
                                new { name = "Id", dataType = "guid" },
                                new { name = "SinkModifiedOn", dataType = "dateTime" },
                                new { name = "versionnumber", dataType = "int64" },
                                new { name = "IsDelete", dataType = "boolean" },
                                new { name = "name", dataType = "string" },
                                new { name = "amount", dataType = "decimal" },
                            },
                        },
                    },
                };
                Write($"{CdmFolder}/{entity}-model.json", JsonSerializer.Serialize(model));
            }

            OpenNext();
        }

        public void Publish(params SourceRow[] rows)
        {
            var snapshot = File.ReadAllText(Path.Combine(_root, "Changelog", "changelog.info")).Trim();
            var modified = _clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
            foreach (var group in rows.GroupBy(r => r.Entity))
            {
                var lines = group.Select(r => string.Join(',',
                    r.Id.ToString(), modified, (++_version).ToString(CultureInfo.InvariantCulture),
                    r.IsDelete ? "True" : "False",
                    r.IsDelete ? "" : $"\"{r.Name}\"",
                    r.IsDelete ? "" : r.Amount.ToString("0.00", CultureInfo.InvariantCulture)));
                Write($"{snapshot}/{group.Key}/1.csv", string.Join("\n", lines) + "\n");
            }

            var entities = _entities.Select(entity =>
            {
                var csv = Path.Combine(_root, snapshot, entity, "1.csv");
                return File.Exists(csv)
                    ? (object)new { name = entity, partitions = new[] { new { name = "1", location = $"https://localhost/synapse/{snapshot}/{entity}/1.csv" } } }
                    : new { name = entity };
            }).ToArray();
            Write($"{snapshot}/model.json", JsonSerializer.Serialize(new { name = "cdm", entities }));
            OpenNext();
        }

        private void OpenNext()
        {
            _clock = _clock.AddHours(1);
            var folder = _clock.UtcDateTime.ToString("yyyy-MM-dd'T'HH.mm.ss'Z'", CultureInfo.InvariantCulture);
            Directory.CreateDirectory(Path.Combine(_root, folder));
            Write("Changelog/changelog.info", folder + "\n");
        }

        private void Write(string relative, string content)
        {
            var path = Path.Combine(_root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
    }

    // Descargas completas (OpenParquetReadAsync: ADLS baja el blob entero) y HEAD, con la etapa del
    // job en curso en ese momento.
    internal sealed class Meter
    {
        private readonly object _lock = new();
        private readonly List<(string Stage, string Path, long Bytes)> _opens = [];
        private readonly List<(string Stage, string Path)> _heads = [];

        public void Open(string stage, string path, long bytes)
        {
            lock (_lock)
            {
                _opens.Add((stage, path.Replace('\\', '/'), bytes));
            }
        }

        public void Head(string stage, string path)
        {
            lock (_lock)
            {
                _heads.Add((stage, path.Replace('\\', '/')));
            }
        }

        public List<(string Stage, string Path, long Bytes)> TakeOpens()
        {
            lock (_lock)
            {
                var taken = _opens.ToList();
                _opens.Clear();
                return taken;
            }
        }

        public List<(string Stage, string Path)> TakeHeads()
        {
            lock (_lock)
            {
                var taken = _heads.ToList();
                _heads.Clear();
                return taken;
            }
        }
    }

    // Almacén "ADLS": da ETag (hash del contenido) y tamaño por HEAD y cuenta las descargas. Contar
    // filas y renombrar no bajan el fichero (AdlsClient lee el footer por rangos y renombra en el
    // servidor): van al almacén de dentro sin contar.
    internal sealed class AdlsLikeStore(IParquetStore inner, Meter meter, Func<string> stage) : IParquetStore
    {
        public async Task<ParquetFileProperties?> GetParquetPropertiesAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            meter.Head(stage(), blobPath);
            await using var stream = await inner.OpenParquetReadAsync(blobPath, cancellationToken);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
            return new ParquetFileProperties(hash, stream.Length);
        }

        public async Task<Stream> OpenParquetReadAsync(string blobPath, CancellationToken cancellationToken = default)
        {
            var stream = await inner.OpenParquetReadAsync(blobPath, cancellationToken);
            meter.Open(stage(), blobPath, stream.Length);
            return stream;
        }

        public Task UploadParquetAsync(string blobPath, Stream content, CancellationToken cancellationToken = default) => inner.UploadParquetAsync(blobPath, content, cancellationToken);
        public Task<bool> ParquetExistsAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ParquetExistsAsync(blobPath, cancellationToken);
        public Task DeleteParquetAsync(string blobPath, CancellationToken cancellationToken = default) => inner.DeleteParquetAsync(blobPath, cancellationToken);
        public Task<IReadOnlyList<ParquetArtifact>> ListParquetAsync(string prefix, CancellationToken cancellationToken = default) => inner.ListParquetAsync(prefix, cancellationToken);
        public Task<long> CountParquetRowsAsync(string blobPath, bool excludeDeleteRows = false, CancellationToken cancellationToken = default) => inner.CountParquetRowsAsync(blobPath, excludeDeleteRows, cancellationToken);
        public Task UploadTextAsync(string blobPath, string content, CancellationToken cancellationToken = default) => inner.UploadTextAsync(blobPath, content, cancellationToken);
        public Task<string?> ReadTextAsync(string blobPath, CancellationToken cancellationToken = default) => inner.ReadTextAsync(blobPath, cancellationToken);
        public Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken = default) => inner.MoveAsync(fromPath, toPath, cancellationToken);
    }

    // La fábrica real, con el almacén de Parquet envuelto en AdlsLikeStore.
    private sealed class MeteredAdlsFactory(AdlsClientFactory inner, Meter meter, IServiceProvider services) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) => inner.CreateAsync(connectionId, cancellationToken);

        public async Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            new AdlsLikeStore(await inner.CreateParquetStoreAsync(connectionId, cancellationToken), meter, Stage);

        public async Task<IParquetStore> CreateParquetStoreAsync(Connection connection, CancellationToken cancellationToken = default) =>
            new AdlsLikeStore(await inner.CreateParquetStoreAsync(connection, cancellationToken), meter, Stage);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) => inner.TestAsync(connectionId, cancellationToken);
        public Task<(bool Ok, string Message)> TestAsync(Connection connection, CancellationToken cancellationToken = default) => inner.TestAsync(connection, cancellationToken);
        public string? SnapshotStoreKey(string connectionId) => inner.SnapshotStoreKey(connectionId);

        private string Stage() =>
            services.GetRequiredService<IJobService>().ListRunning() is [var job, ..]
                ? $"{job.Type}/{job.CurrentStage}"
                : "fuera de un job";
    }

    private sealed class MeteredFactory : TestWebApplicationFactoryBase
    {
        public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "sluice-r7-data-" + Guid.NewGuid().ToString("N"));

        public string LocalRoot { get; } = Path.Combine(Path.GetTempPath(), "sluice-r7-source-" + Guid.NewGuid().ToString("N"));

        public Meter Meter { get; } = new();

        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["UI_API_KEY"] = ApiKey,
            ["EXECUTION_MODE"] = "local",
            ["DATA_DIR"] = DataDir,
            ["LOCAL_SOURCE_ROOT"] = LocalRoot,
        };

        protected override void ConfigureTestServices(IServiceCollection services)
        {
            services.AddSingleton<AdlsClientFactory>();
            services.AddSingleton<IAdlsClientFactory>(sp => new MeteredAdlsFactory(sp.GetRequiredService<AdlsClientFactory>(), Meter, sp));
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(LocalRoot))
            {
                try
                {
                    Directory.Delete(LocalRoot, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Temporal: Windows puede tener aún un fichero abierto.
                }
            }
        }
    }
}
