using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Sluice.Portal.Models;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// T4: el camino completo con las tres etapas de verdad, contra el SQL Server de pruebas
// (SLUICE_TEST_SQL, ver SqlFactAttribute). A diferencia del "E2E monolito"
// (MonolithPipelineFlowTests), aquí no se sustituye ningún ejecutor: el portal arranca con su DI
// real en modo monolito, el origen es una carpeta local con la forma de Synapse Link (conexión
// "local", LOCAL_SOURCE_ROOT), el Parquet queda en disco temporal y todo se lanza por la API como
// lo haría un operador (POST /run, /reconcile). Así se ejercitan los enlaces ingest → SQL
// (manifest, delta, PendingSql) y SqlExecutor → SqlMergeExecutor que los tests unitarios cubren
// con fakes. Cada test mira el resultado observable: filas y valores en SQL, estado y eventos
// del job, e informe de conciliación.
public sealed class RealStagesPipelineIntegrationTests : IDisposable
{
    private const string Schema = "dbo";
    private const string ApiKey = "t4-real-stages-key";

    private static readonly TimeSpan JobTimeout = TimeSpan.FromMinutes(3);

    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly List<string> _tables = [];
    private RealStagesFactory? _factory;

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

    // Carga inicial de dos tablas, un incremental con alta, cambio y borrado en una de ellas, una
    // conciliación explícita limpia y otra tras borrar una fila a mano en SQL, que la detecta.
    [SqlFact]
    public async Task Ingest_sql_and_reconcile_load_a_synapse_folder_and_follow_its_changes()
    {
        var cust = Table("cust");
        var vend = Table("vend");
        var (client, source, pipelineId) = await StartAsync([cust, vend]);

        // ---- 1. Carga inicial ----
        var c = Enumerable.Range(0, 5).Select(i => new SourceRow(cust, SourceRow.IdOf(cust, i), $"cliente {i}", 100m + i)).ToArray();
        var v = Enumerable.Range(0, 3).Select(i => new SourceRow(vend, SourceRow.IdOf(vend, i), $"proveedor {i}", 10.5m * (i + 1))).ToArray();
        source.Publish([.. c, .. v]);

        var j1 = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");
        AssertOk(j1);
        Assert.Equal(("done", "done", "done"), (j1.StageStatus["ingest"], j1.StageStatus["sql"], j1.StageStatus["reconcile"]));
        Assert.Contains(j1.Events, e => e.MessageKey == "Event.Sql.EntityMerged" && e.Message.StartsWith($"{cust}: merged 5,", StringComparison.Ordinal));
        Assert.Contains(j1.Events, e => e.MessageKey == "Event.Sql.EntityMerged" && e.Message.StartsWith($"{vend}: merged 3,", StringComparison.Ordinal));
        await AssertTableAsync(cust, c);
        await AssertTableAsync(vend, v);
        AssertReconcile(await ReportAsync(client, pipelineId), j1.Id, (cust, 5, 5), (vend, 3, 3));
        Assert.False(SummaryBool(j1, "reconcilePartial"));
        await AssertNoColumnDriftAsync(client, pipelineId, j1, cust, vend);

        // ---- 2. Incremental: cambio, alta y borrado en cust; vend no cambia ----
        var updated = c[1] with { Name = "cliente 1 cambiado", Amount = 999.99m };
        var added = new SourceRow(cust, SourceRow.IdOf(cust, 5), "cliente 5", 105m);
        var deleted = c[2] with { IsDelete = true };
        source.Publish(updated, added, deleted);

        var j2 = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");
        AssertOk(j2);
        // El delta del ingest llega a SQL: solo las dos filas nuevas o cambiadas, no la tabla entera,
        // y el borrado de F&O se aplica en el destino. vend no estaba en el snapshot: no se toca.
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.EntityMergedDelta" && e.Message.StartsWith($"{cust}: merged 2 (delta), table count 5", StringComparison.Ordinal));
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.SourceDeletesApplied" && e.Message.StartsWith($"{cust}: 1 fila", StringComparison.Ordinal));
        Assert.DoesNotContain(j2.Events, e => e.Message.StartsWith($"{vend}:", StringComparison.Ordinal));
        await AssertTableAsync(cust, [c[0], updated, c[3], c[4], added]);
        await AssertTableAsync(vend, v);
        AssertReconcile(await ReportAsync(client, pipelineId), j2.Id, (cust, 5, 5));
        await AssertNoColumnDriftAsync(client, pipelineId, j2, cust, vend);

        // ---- 3. Conciliación explícita (todas las tablas del pipeline): limpia ----
        var r1 = await RunAsync(client, $"/api/pipelines/{pipelineId}/reconcile");
        AssertOk(r1);
        Assert.Equal(("skipped", "skipped", "done"), (r1.StageStatus["ingest"], r1.StageStatus["sql"], r1.StageStatus["reconcile"]));
        AssertReconcile(await ReportAsync(client, pipelineId), r1.Id, (cust, 5, 5), (vend, 3, 3));

        // ---- 4. Divergencia provocada a mano en SQL: falta una fila de vend ----
        await ExecAsync($"DELETE FROM [{Schema}].[{vend}] WHERE [Id] = '{v[0].Id}';");
        var r2 = await RunAsync(client, $"/api/pipelines/{pipelineId}/reconcile");
        Assert.Equal(JobStatus.Partial, r2.Status);
        Assert.True(SummaryBool(r2, "reconcilePartial"));
        var report = await ReportAsync(client, pipelineId);
        Assert.Equal(r2.Id, report.JobId);
        Assert.True(report.IsPartial);
        var vendResult = Assert.Single(report.Entities, e => e.Entity == vend);
        Assert.Equal((3L, 2L), (vendResult.SourceRows, vendResult.DestinationRows));
        Assert.True(vendResult.DivergencePct > 30, $"Divergencia de {vend}: {vendResult.DivergencePct}");
        Assert.Equal(0, Assert.Single(report.Entities, e => e.Entity == cust).DivergencePct);
        Assert.Equal(vendResult.DivergencePct, report.MaxDivergencePct);

        // ---- 5. Control positivo de la comprobación de columnas: con el esquema del parser real, un
        // tipo cambiado a mano en SQL y una columna añadida a mano sí se detectan (las aserciones de
        // arriba no son vacías) ----
        await ExecAsync($"ALTER TABLE [{Schema}].[{cust}] ALTER COLUMN [amount] DECIMAL(18,2) NULL; ALTER TABLE [{Schema}].[{cust}] ADD [manual] INT NULL;");
        source.Publish(new SourceRow(cust, SourceRow.IdOf(cust, 6), "cliente 6", 106m));
        var j3 = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");
        Assert.Equal((JobStatus.Ok, "done"), (j3.Status, j3.StageStatus["sql"]));
        var warning = Assert.Single(j3.Events, e => e.Level != EventLevel.Info);
        Assert.Equal("Event.Sql.ColumnTypeMismatch", warning.MessageKey);
        Assert.StartsWith($"{cust}: 1 columna(s)", warning.Message, StringComparison.Ordinal);
        Assert.Contains("amount (DECIMAL(18,2) → DECIMAL(38,6))", warning.Message, StringComparison.Ordinal);
        var tables = (await StateAsync(client, pipelineId)).Tables;
        Assert.Equal(["amount DECIMAL(18,2) DECIMAL(38,6)"], tables[cust].TypeMismatches!.Select(m => $"{m.Column} {m.SqlType} {m.SourceType}"));
        Assert.Equal(["manual"], tables[cust].ColumnsNotInSource!);
        Assert.Null(tables[vend].TypeMismatches);
        Assert.Null(tables[vend].ColumnsNotInSource);
    }

    // La clase de fallo de D1: una tabla cuyo MERGE falló
    // tiene que cargarse en el siguiente "Ejecutar" aunque no traiga snapshots nuevos. Aquí el
    // fallo es real: la tabla destino ya existe con la columna name como INT y el texto no
    // convierte. Se arregla la tabla a mano y se vuelve a ejecutar sin datos nuevos.
    [SqlFact]
    public async Task A_table_whose_merge_failed_is_loaded_by_the_next_run_even_without_new_snapshots()
    {
        var broken = Table("broken");
        var healthy = Table("healthy");
        var (client, source, pipelineId) = await StartAsync([broken, healthy]);
        await ExecAsync($"CREATE TABLE [{Schema}].[{broken}] ([Id] UNIQUEIDENTIFIER NOT NULL, [SinkModifiedOn] DATETIME2(7) NULL, [name] INT NULL);");

        var b = Enumerable.Range(0, 4).Select(i => new SourceRow(broken, SourceRow.IdOf(broken, i), $"texto {i}", i)).ToArray();
        var h = Enumerable.Range(0, 2).Select(i => new SourceRow(healthy, SourceRow.IdOf(healthy, i), $"sana {i}", i)).ToArray();
        source.Publish([.. b, .. h]);

        var j1 = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");
        Assert.Equal(JobStatus.Partial, j1.Status);
        Assert.Equal("error", j1.StageStatus["sql"]);
        Assert.Contains(j1.Events, e => e.MessageKey == "Event.Sql.EntityFailed" && e.Message.StartsWith($"{broken}:", StringComparison.Ordinal));
        Assert.Equal(0, await CountAsync(broken));
        await AssertTableAsync(healthy, h);

        // El operador arregla la tabla (la borra; SQL la vuelve a crear) y pulsa "Ejecutar" sin
        // snapshots nuevos en el origen.
        await ExecAsync($"DROP TABLE [{Schema}].[{broken}];");
        var j2 = await RunAsync(client, $"/api/pipelines/{pipelineId}/run");

        AssertOk(j2);
        await AssertTableAsync(broken, b);
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.PendingFullMerge" && e.Message.StartsWith($"{broken}:", StringComparison.Ordinal));
        await AssertTableAsync(healthy, h);
        AssertReconcile(await ReportAsync(client, pipelineId), j2.Id, (broken, 4, 4));
    }

    // ---- Arranque ----

    private string Table(string name)
    {
        var table = $"t4{name}_{_suffix}";
        _tables.Add(table);
        return table;
    }

    // El portal con su DI real, el origen local con las entidades definidas y, por la API, las dos
    // conexiones y el pipeline (sin scheduler: solo corre lo que el test lanza).
    private async Task<(HttpClient Client, SynapseSource Source, string PipelineId)> StartAsync(IReadOnlyList<string> entities)
    {
        var connectionString = SqlFactAttribute.RequireConnectionString();
        _factory = new RealStagesFactory();
        var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true });
        (await client.PostAsJsonAsync("/auth/login", new { Key = ApiKey })).EnsureSuccessStatusCode();

        var source = new SynapseSource(_factory.LocalRoot, "synapse", entities);
        var sourceId = $"t4-src-{_suffix}";
        var destinationId = $"t4-dst-{_suffix}";
        var pipelineId = $"t4-pipe-{_suffix}";
        await PostAsync(client, "/api/connections", new Connection
        {
            Id = sourceId,
            Name = "T4 origen local",
            Role = ConnectionRole.Source,
            Type = "local",
            Config = new Dictionary<string, string?> { ["container"] = "synapse", ["parquet_container"] = "parquet" },
        });
        await PostAsync(client, "/api/connections", new Connection
        {
            Id = destinationId,
            Name = "T4 SQL",
            Role = ConnectionRole.Destination,
            Type = "sqlserver",
            Config = SqlTestConnections.Fields(connectionString),
        });
        await PostAsync(client, "/api/pipelines", new Pipeline
        {
            Id = pipelineId,
            Name = "T4 etapas reales",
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

    // Lanza el job y espera a que se cierre (FinishedAt): el worker del monolito encadena las etapas.
    private static async Task<Job> RunAsync(HttpClient client, string url)
    {
        var response = await client.PostAsync(url, null);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"POST {url}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var jobId = (await response.Content.ReadFromJsonAsync<Job>())!.Id;

        var deadline = DateTime.UtcNow + JobTimeout;
        while (true)
        {
            var job = await client.GetFromJsonAsync<Job>($"/api/jobs/{jobId}");
            if (job?.FinishedAt is not null)
            {
                return job;
            }

            Assert.True(DateTime.UtcNow < deadline, $"El job {jobId} no terminó en {JobTimeout}: {job?.Status}, etapas {string.Join(", ", job?.StageStatus.Select(s => $"{s.Key}={s.Value}") ?? [])}.");
            await Task.Delay(250);
        }
    }

    private static async Task<ReconcileReport> ReportAsync(HttpClient client, string pipelineId) =>
        (await client.GetFromJsonAsync<ReconcileReport>($"/api/pipelines/{pipelineId}/reports/reconcile"))!;

    // ---- Afirmaciones ----

    // Ok y sin errores ni avisos en la línea de tiempo: un fallo del producto se ve con su mensaje
    // (la divergencia de la conciliación es un evento Info: también se muestra).
    private static void AssertOk(Job job)
    {
        var problems = job.Events.Where(e => e.Level != EventLevel.Info).Select(e => $"{e.Level}: {e.Message}").ToList();
        Assert.True(job.Status == JobStatus.Ok && problems.Count == 0,
            $"El job {job.Id} ({job.Type}) acabó {job.Status} (divergencia máxima {job.Summary.GetValueOrDefault("maxDivergencePct")}): {string.Join(" | ", problems)}");
    }

    // El informe es el de ese job, limpio, y trae exactamente esas tablas con esos conteos.
    private static void AssertReconcile(ReconcileReport report, string jobId, params (string Entity, long Source, long Destination)[] expected)
    {
        Assert.Equal(jobId, report.JobId);
        Assert.False(report.IsPartial, $"Conciliación de {jobId} con divergencia: {string.Join(", ", report.Entities.Select(e => $"{e.Entity} {e.SourceRows}/{e.DestinationRows}"))}");
        Assert.Equal(0, report.MaxDivergencePct);
        Assert.Equal(
            expected.OrderBy(e => e.Entity, StringComparer.Ordinal).ToList(),
            report.Entities.Select(e => (e.Entity, e.SourceRows, e.DestinationRows)).OrderBy(e => e.Entity, StringComparer.Ordinal).ToList());
    }

    private static async Task<PipelineState> StateAsync(HttpClient client, string pipelineId) =>
        (await client.GetFromJsonAsync<PipelineState>($"/api/pipelines/{pipelineId}/status"))!;

    // Con el esquema que deja el parser real (CdmSchemaParser) la comprobación de columnas de la etapa
    // SQL no ve nada: ni aviso de tipo distinto en el job ni marca en ninguna tabla del estado.
    private static async Task AssertNoColumnDriftAsync(HttpClient client, string pipelineId, Job job, params string[] tables)
    {
        Assert.DoesNotContain(job.Events, e => e.MessageKey == "Event.Sql.ColumnTypeMismatch");
        var state = await StateAsync(client, pipelineId);
        Assert.Equal(tables.Order(StringComparer.OrdinalIgnoreCase), state.Tables.Keys.Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(state.Tables, t => Assert.True(t.Value.TypeMismatches is null && t.Value.ColumnsNotInSource is null,
            $"{t.Key}: tipos {string.Join("; ", t.Value.TypeMismatches?.Select(m => $"{m.Column} {m.SqlType} {m.SourceType}") ?? [])}, no enviadas {string.Join(", ", t.Value.ColumnsNotInSource ?? [])}"));
    }

    private static bool SummaryBool(Job job, string key) =>
        job.Summary.GetValueOrDefault(key) is JsonElement { ValueKind: JsonValueKind.True };

    // La tabla tiene exactamente esas filas (sin las de borrado), con su nombre e importe.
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

    private static async Task<long> CountAsync(string table)
    {
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(1) FROM [{Schema}].[{table}];";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task ExecAsync(string sql)
    {
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // ---- Origen y portal ----

    // Una fila del origen; IsDelete = fila de borrado de F&O (solo campos de sistema).
    private sealed record SourceRow(string Entity, Guid Id, string Name, decimal Amount, bool IsDelete = false)
    {
        public static Guid IdOf(string entity, int index) =>
            new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes($"{entity}:{index}")));
    }

    // Container de Synapse Link en una carpeta (el contrato que lee LocalFolderClient, como el
    // SynapseLinkFolder de la UAT y DemoDataGenerator, pero con filas fijas): esquemas CDM en
    // Microsoft.Athena.TrickleFeedService/, snapshots con CSV sin cabecera y model.json, y el
    // changelog apuntando a la carpeta en curso (solo las anteriores se procesan). Columnas: las de
    // sistema de F&O (Id, SinkModifiedOn, versionnumber, IsDelete) y name y amount.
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

        // Escribe las filas en la carpeta en curso y la cierra: el changelog pasa a la siguiente.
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

    // El portal real en modo monolito, sin sustituir ningún ejecutor, con DATA_DIR y la raíz del
    // origen local temporales.
    private sealed class RealStagesFactory : TestWebApplicationFactoryBase
    {
        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-t4-data-" + Guid.NewGuid().ToString("N"));

        public string LocalRoot { get; } = Path.Combine(Path.GetTempPath(), "sluice-t4-source-" + Guid.NewGuid().ToString("N"));

        protected override IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>
        {
            ["UI_API_KEY"] = ApiKey,
            ["EXECUTION_MODE"] = "local",
            ["DATA_DIR"] = _dataDir,
            ["LOCAL_SOURCE_ROOT"] = LocalRoot,
        };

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
