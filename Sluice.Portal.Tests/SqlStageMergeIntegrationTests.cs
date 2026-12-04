using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// La etapa SQL de punta a punta contra un SQL Server real (SLUICE_TEST_SQL, ver SqlFactAttribute):
// SqlExecutor con el SqlMergeExecutor y el SqlConnectionFactory de verdad, leyendo el parquet
// consolidado (y el delta) que escribe ParquetMaterializer, como lo deja el ingest. Cada test mira
// el RESULTADO en la tabla con una consulta, no el SQL generado:
//  - ida y vuelta de todos los tipos que produce SqlTypeMapper, en la carga inicial (inserción
//    directa en la tabla vacía) y en el incremental (staging + MERGE);
//  - deriva de esquema: columna nueva, texto que crece, columna que desaparece, cambio de tipo;
//  - volumen por encima del lote (SqlMergeExecutor.BatchSize) con actualizaciones, altas y borrados;
//  - borrados de F&O (IsDelete) y dos versiones del mismo Id en un lote.
public sealed class SqlStageMergeIntegrationTests : IDisposable
{
    private const string Schema = "dbo";

    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-06-01T00:00:00Z");
    private static readonly DateTimeOffset T2 = DateTimeOffset.Parse("2026-06-02T00:00:00Z");
    private static readonly DateTimeOffset T3 = DateTimeOffset.Parse("2026-06-03T00:00:00Z");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-sqlstage-" + Guid.NewGuid().ToString("N"));
    private readonly string _suffix = Guid.NewGuid().ToString("N")[..8];
    private readonly string _pipelineId;
    private readonly IOptions<AppOptions> _options;
    private readonly JobService _jobs;
    private readonly IngestManifestStore _manifests;
    private readonly PipelineStateStore _states;
    private readonly LocalParquetStore _parquet;
    private readonly ConnectionStore _connections;
    private readonly ConnectionSecretProtector _protector;
    private readonly PipelineService _pipelines;
    private readonly ColumnSelectionStore _columns;
    private readonly List<string> _tables = [];
    private int _runs;

    public SqlStageMergeIntegrationTests()
    {
        Directory.CreateDirectory(_dataDir);
        _pipelineId = "pipe-stage-" + _suffix;
        _options = Options.Create(new AppOptions { DataDir = _dataDir, TranslateEnums = false });
        _jobs = new JobService(new JobStore(_options));
        _manifests = new IngestManifestStore(_options);
        _states = new PipelineStateStore(_options);
        _columns = new ColumnSelectionStore(_options);
        _parquet = new LocalParquetStore(Path.Combine(_dataDir, "parquet"));
        _protector = new ConnectionSecretProtector(new EphemeralDataProtectionProvider());
        _connections = new ConnectionStore(_options, _protector);
        var store = new PipelineStore(_options);
        store.Save(new Pipeline { Id = _pipelineId, Name = "Stage", SourceId = "src-1", DestinationId = "dst-1", Enabled = true, DeleteMode = DeleteMode.Delete });
        _pipelines = TestPipelines.Create(_options, store, _connections, jobs: _jobs);
    }

    public void Dispose()
    {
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

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // ---- 1. Tipos ----

    private static CdmEntitySchema TypesSchema(string entity) => new()
    {
        EntityName = entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
            new CdmAttribute { Name = "Flag", SqlType = "BIT" },
            new CdmAttribute { Name = "Amount", SqlType = "DECIMAL(38,6)" },
            new CdmAttribute { Name = "Ratio", SqlType = "DECIMAL(32,16)" },
            new CdmAttribute { Name = "Score", SqlType = "FLOAT" },
            new CdmAttribute { Name = "Qty", SqlType = "INT" },
            new CdmAttribute { Name = "Big", SqlType = "BIGINT" },
            new CdmAttribute { Name = "Small", SqlType = "SMALLINT" },
            new CdmAttribute { Name = "Stamp", SqlType = "DATETIME2(7)" },
            new CdmAttribute { Name = "StampTz", SqlType = "DATETIMEOFFSET(7)" },
            new CdmAttribute { Name = "RefId", SqlType = "UNIQUEIDENTIFIER" },
            new CdmAttribute { Name = "Code", SqlType = "NVARCHAR(MAX)" },
            new CdmAttribute { Name = "Notes", SqlType = "NVARCHAR(MAX)" },
            // Tipo de una tabla de una versión antigua: EnsureTableAsync lo amplía a MAX.
            new CdmAttribute { Name = "Legacy", SqlType = "NVARCHAR(50)" },
        ],
    };

    // Juegos de valores de las columnas de datos (sin Id ni SinkModifiedOn), con los tipos que deja
    // CsvEntityReader en las filas: enteros como long y fechas como DateTimeOffset.
    private static readonly string LongUnicode = string.Concat(Enumerable.Repeat("ñandú 日本語 😀 ", 9_000));

    private static Dictionary<string, object?> Values(string set) => set switch
    {
        "max" => new()
        {
            ["Flag"] = true,
            // DECIMAL(38,6): 20 dígitos enteros (los que admite el campo decimal del parquet, escala 18).
            ["Amount"] = 99_999_999_999_999_999_999.999999m,
            ["Ratio"] = 1_234_567_890_123.4567890123456789m,
            ["Score"] = double.MaxValue,
            ["Qty"] = (long)int.MaxValue,
            ["Big"] = long.MaxValue,
            ["Small"] = (long)short.MaxValue,
            ["Stamp"] = new DateTimeOffset(DateTime.MaxValue.Ticks, TimeSpan.Zero), // 9999-12-31 23:59:59.9999999
            ["StampTz"] = new DateTimeOffset(2026, 6, 8, 12, 34, 56, TimeSpan.FromHours(2)).AddTicks(1_234_567),
            ["RefId"] = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"),
            ["Code"] = "ñandú – 日本語 😀 'comilla' \"doble\" ]] [x]",
            ["Notes"] = LongUnicode,
            ["Legacy"] = new string('L', 50),
        },
        "min" => new()
        {
            ["Flag"] = false,
            ["Amount"] = -99_999_999_999_999_999_999.999999m,
            ["Ratio"] = -0.0000000000000001m,
            ["Score"] = double.MinValue,
            ["Qty"] = (long)int.MinValue,
            ["Big"] = long.MinValue,
            ["Small"] = (long)short.MinValue,
            ["Stamp"] = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ["StampTz"] = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.FromHours(-5)),
            ["RefId"] = Guid.Empty,
            // Cadena vacía: en la tabla tiene que quedar '' y no NULL.
            ["Code"] = "",
            ["Notes"] = "",
            ["Legacy"] = "",
        },
        "zero" => new()
        {
            ["Flag"] = false,
            ["Amount"] = 0m,
            ["Ratio"] = 0m,
            ["Score"] = 0.0,
            ["Qty"] = 0L,
            ["Big"] = 0L,
            ["Small"] = 0L,
            ["Stamp"] = new DateTimeOffset(2000, 2, 29, 0, 0, 0, TimeSpan.Zero).AddTicks(1),
            ["StampTz"] = new DateTimeOffset(2000, 2, 29, 23, 59, 59, TimeSpan.FromHours(14)),
            ["RefId"] = Guid.Parse("00000000-0000-0000-0000-000000000001"),
            ["Code"] = " ",
            ["Notes"] = "x",
            ["Legacy"] = "0",
        },
        "typical" => new()
        {
            ["Flag"] = true,
            ["Amount"] = 1234.5m,
            ["Ratio"] = 0.1m,
            ["Score"] = 0.1,
            ["Qty"] = 42L,
            ["Big"] = 1L << 40,
            ["Small"] = 7L,
            ["Stamp"] = DateTimeOffset.Parse("2026-06-08T10:11:12.1234567Z"),
            ["StampTz"] = DateTimeOffset.Parse("2026-06-08T10:11:12.1234567-03:00"),
            ["RefId"] = Guid.Parse("12345678-90ab-cdef-1234-567890abcdef"),
            ["Code"] = "abc",
            ["Notes"] = new string('ñ', 4_001),
            ["Legacy"] = "typical",
        },
        "tiny" => new()
        {
            ["Flag"] = false,
            ["Amount"] = 0.000001m,
            ["Ratio"] = 0.0000000000000001m,
            ["Score"] = 2.2250738585072014E-308, // el menor FLOAT normal
            ["Qty"] = -1L,
            ["Big"] = -1L,
            ["Small"] = -1L,
            ["Stamp"] = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1),
            ["StampTz"] = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.FromHours(-12)),
            ["RefId"] = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"),
            ["Code"] = "\t\r\n",
            ["Notes"] = "😀",
            ["Legacy"] = " espacios ",
        },
        "null" => TypesSchema("x").Attributes
            .Where(a => a.Name is not ("Id" or "SinkModifiedOn" or "IsDelete"))
            .ToDictionary(a => a.Name, _ => (object?)null),
        _ => throw new ArgumentOutOfRangeException(nameof(set)),
    };

    private static Dictionary<string, object?> TypedRow(Guid id, DateTimeOffset wm, string set)
    {
        var row = Values(set);
        row["Id"] = id;
        row["SinkModifiedOn"] = wm;
        row["IsDelete"] = null;
        return row;
    }

    // Carga inicial (tabla vacía → inserción directa) y luego un incremental con delta (staging +
    // MERGE) que cambia cada columna de cada fila: valor → otro valor, valor → NULL, NULL → valor.
    [SqlFact]
    public async Task Every_mapped_type_round_trips_exactly_on_the_first_load_and_on_the_incremental_merge()
    {
        var entity = Table("types");
        var schema = TypesSchema(entity);
        var ids = Enumerable.Range(0, 7).Select(_ => Guid.NewGuid()).ToArray();
        var first = new[] { "max", "min", "zero", "null", "typical", "tiny" }
            .Select((set, i) => TypedRow(ids[i], T1, set)).ToList();

        var j1 = await RunAsync(entity, JobType.Incremental, schema, first);
        AssertSqlDone(j1);
        await AssertTableMatchesAsync(entity, schema, first);
        // La columna NVARCHAR(50) de la tabla antigua pasó a MAX.
        Assert.Equal(-1, (await ColumnsAsync(entity))["Legacy"].Length);

        var second = new[] { "min", "max", "null", "typical", "tiny", "zero", "max" }
            .Select((set, i) => TypedRow(ids[i], T2, set)).ToList();
        var j2 = await RunAsync(entity, JobType.Incremental, schema, second, delta: second);
        AssertSqlDone(j2);
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.EntityMergedDelta");
        await AssertTableMatchesAsync(entity, schema, second);
    }

    // Guarda contra el falso positivo de la comprobación de columnas (ColumnDrift), medida contra el SQL
    // real: lo que devuelve INFORMATION_SCHEMA para cada tipo que crea la etapa casa con el tipo del
    // origen. Primera carga (CREATE con todos los tipos de SqlTypeMapper y un NVARCHAR(50) de una tabla
    // antigua, que la etapa amplía) y dos incrementales con una columna excluida en el catálogo que
    // sigue en SQL y una etiqueta de enum huérfana: ni aviso ni marca. Al final, un cambio a mano
    // en SQL sí se detecta.
    [SqlFact]
    public async Task The_column_check_finds_nothing_on_a_table_with_every_mapped_type_an_excluded_column_and_an_orphan_label()
    {
        var entity = Table("nodrift");
        var schema = TypesSchema(entity);
        schema.Attributes.Add(new CdmAttribute { Name = "Dropped", SqlType = "INT" });
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var first = new[] { "max", "null", "typical" }.Select((set, i) => TypedRow(ids[i], T1, set)).ToList();

        var j1 = await RunAsync(entity, JobType.Incremental, schema, first);
        AssertSqlDone(j1);
        AssertNoColumnDrift(j1, entity);

        // La columna excluida sigue en SQL; la etiqueta, de cuando la traducción de enums estaba activa.
        _columns.SetExcluded(_pipelineId, entity, ["Dropped"]);
        await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] ADD [Qty_$label] NVARCHAR(MAX) NULL;");
        for (var run = 0; run < 2; run++)
        {
            var rows = new[] { "min", "tiny", "zero" }.Select((set, i) => TypedRow(ids[i], run == 0 ? T2 : T3, set)).ToList();
            var job = await RunAsync(entity, JobType.Incremental, schema, rows, delta: rows);
            AssertSqlDone(job);
            Assert.Contains(job.Events, e => e.MessageKey == "Event.Sql.ExcludedColumnsRemain");
            AssertNoColumnDrift(job, entity);
        }

        // Lo que lee la comprobación, columna a columna.
        var loaded = ColumnSelection.Apply(schema, new HashSet<string>(["Dropped"]));
        loaded.Attributes.Add(new CdmAttribute { Name = "Qty_$label", SqlType = "NVARCHAR(MAX)" });
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        var merge = new SqlMergeExecutor();
        var columns = await merge.GetColumnTypesAsync(conn, Schema, entity);
        Assert.Equal(
            [
                "Id UNIQUEIDENTIFIER", "SinkModifiedOn DATETIME2(7)", "IsDelete BIT", "Flag BIT", "Amount DECIMAL(38,6)",
                "Ratio DECIMAL(32,16)", "Score FLOAT", "Qty INT", "Big BIGINT", "Small SMALLINT", "Stamp DATETIME2(7)",
                "StampTz DATETIMEOFFSET(7)", "RefId UNIQUEIDENTIFIER", "Code NVARCHAR(MAX)", "Notes NVARCHAR(MAX)",
                "Legacy NVARCHAR(MAX)", "Dropped INT", "Qty_$label NVARCHAR(MAX)",
            ],
            columns.Select(c => $"{c.Name} {ColumnDrift.Describe(c)}"));
        Assert.Equal((null, null), ColumnDrift.Compare(columns, loaded, new HashSet<string>(["Dropped"])));

        await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] ALTER COLUMN [Small] INT NULL;");
        var (mismatches, _) = ColumnDrift.Compare(await merge.GetColumnTypesAsync(conn, Schema, entity), loaded, new HashSet<string>(["Dropped"]));
        Assert.Equal([new ColumnTypeMismatch("Small", "INT", "SMALLINT")], mismatches);
    }

    // DATETIMEOFFSET viaja por el parquet como DateTime UTC (el offset de origen se pierde, que es
    // aceptable), pero el instante tiene que llegar intacto. Antes no: SqlMergeExecutor trataba la
    // columna como DateTime (MapClrType/CoerceForSql) y SqlBulkCopy le ponía el offset de la zona
    // horaria del proceso. 12:00+02:00 (10:00Z) quedaba como 10:00-05:00 (15:00Z) con el host en
    // UTC-5; con el host en UTC no se notaba.
    [SqlFact]
    public async Task A_datetimeoffset_keeps_its_instant_whatever_the_host_time_zone()
    {
        var entity = Table("dto");
        var schema = TypesSchema(entity);
        var id = Guid.NewGuid();
        var source = DateTimeOffset.Parse("2026-06-08T12:00:00+02:00");
        var row = TypedRow(id, T1, "null");
        row["StampTz"] = source;

        AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema, [row]));

        var stored = (DateTimeOffset)(await ReadTableAsync(entity, "StampTz"))[id]["StampTz"]!;
        Assert.Equal(source.UtcDateTime, stored.UtcDateTime);
    }

    // Transición con watermark DATETIMEOFFSET: una fila cargada antes del arreglo en un host fuera de
    // UTC tiene la hora de reloj UTC con el offset del host (10:00Z guardado como 10:00-05:00, o como
    // 10:00+05:30). El incremental, por el parquet y el MERGE de delta, compara la hora de reloj: una
    // versión 1 h más vieja no la pisa y una 1 h más nueva sí, sea cual sea el offset viejo. Comparar
    // instantes se saltaría la nueva con -05:00 (11:00Z < 15:00Z) y aplicaría la vieja con +05:30.
    [SqlFact]
    public async Task An_incremental_compares_a_datetimeoffset_watermark_by_wall_clock_against_rows_stored_with_the_host_offset()
    {
        foreach (var (name, oldOffset) in new[] { ("dtowm_minus5", "-05:00"), ("dtowm_plus530", "+05:30") })
        {
            var entity = Table(name);
            var schema = SimpleSchema(entity);
            schema.Attributes[1] = new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIMEOFFSET(7)" };
            var id = Guid.NewGuid();
            await ExecAsync($"CREATE TABLE [{Schema}].[{entity}] ([Id] UNIQUEIDENTIFIER NOT NULL, [SinkModifiedOn] DATETIMEOFFSET(7) NULL, [IsDelete] BIT NULL, [Name] NVARCHAR(MAX) NULL);"
                + $"INSERT INTO [{Schema}].[{entity}] VALUES ('{id}', '2026-06-08T10:00:00{oldOffset}', NULL, N'guardada');");
            var stored = DateTimeOffset.Parse("2026-06-08T10:00:00Z");

            var older = Simple(id, stored.AddHours(-1), "más-vieja");
            AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema, [older], delta: [older]));
            Assert.Equal("guardada", (await ReadTableAsync(entity, "Name"))[id]["Name"]);

            var newer = Simple(id, stored.AddHours(1), "más-nueva");
            AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema, [newer], delta: [newer]));
            var row = (await ReadTableAsync(entity, "Name", "SinkModifiedOn"))[id];
            Assert.Equal("más-nueva", row["Name"]);
            var watermark = (DateTimeOffset)row["SinkModifiedOn"]!;
            Assert.Equal((TimeSpan.Zero, stored.AddHours(1).UtcTicks), (watermark.Offset, watermark.UtcTicks));
        }
    }

    // Un decimal con más decimales que la escala de la columna se redondea (al alejarse de cero, no
    // al par) igual en la inserción directa y en el MERGE, sin error ni aviso.
    [SqlFact]
    public async Task A_decimal_with_more_decimals_than_the_column_scale_is_rounded_half_away_from_zero()
    {
        var entity = Table("decscale");
        var schema = SimpleSchema(entity, new CdmAttribute { Name = "Amount", SqlType = "DECIMAL(38,6)" });
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema,
            [Simple(a, T1, "a", ("Amount", 1.1234565m)), Simple(b, T1, "b", ("Amount", 1.9999999m)), Simple(c, T1, "c", ("Amount", -1.1234565m))]));

        var rows = await ReadTableAsync(entity, "Amount");
        Assert.Equal([1.123457m, 2.000000m, -1.123457m], new[] { a, b, c }.Select(id => (decimal)rows[id]["Amount"]!));

        var merged = new List<Dictionary<string, object?>> { Simple(a, T2, "a", ("Amount", 2.1234565m)), Simple(b, T2, "b", ("Amount", -2.9999995m)) };
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema, merged, delta: merged));

        rows = await ReadTableAsync(entity, "Amount");
        Assert.Equal([2.123457m, -3.000000m], new[] { a, b }.Select(id => (decimal)rows[id]["Amount"]!));
    }

    // ---- 2. Deriva de esquema ----

    // (a) Columna nueva en el origen: EnsureTableAsync la añade (ALTER TABLE ... ADD, NULL); las
    // filas ya cargadas quedan con NULL y las que trae el incremental, con su valor.
    [SqlFact]
    public async Task A_new_source_column_is_added_null_for_loaded_rows_and_filled_for_new_ones()
    {
        var entity = Table("addcol");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var v1 = SimpleSchema(entity);
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a"), Simple(b, T1, "b")]));
        Assert.DoesNotContain("Extra", (await ColumnsAsync(entity)).Keys);

        var v2 = SimpleSchema(entity,
            new CdmAttribute { Name = "Extra", SqlType = "DECIMAL(38,6)" },
            new CdmAttribute { Name = "ExtraText", SqlType = "NVARCHAR(MAX)" });
        var bNew = Simple(b, T2, "b2", ("Extra", 1.5m), ("ExtraText", "uno"));
        var cNew = Simple(c, T2, "c", ("Extra", -2.25m), ("ExtraText", "dos"));
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v2, [Simple(a, T1, "a"), bNew, cNew], delta: [bNew, cNew]));

        var columns = await ColumnsAsync(entity);
        Assert.Equal(("decimal", (int?)null, true), (columns["Extra"].Type, columns["Extra"].Length, columns["Extra"].Nullable));
        Assert.Equal(("nvarchar", (int?)-1, true), (columns["ExtraText"].Type, columns["ExtraText"].Length, columns["ExtraText"].Nullable));
        var rows = await ReadTableAsync(entity, "Name", "Extra", "ExtraText");
        Assert.Equal(3, rows.Count);
        Assert.Equal(((string?)"a", (object?)null, (object?)null), ((string?)rows[a]["Name"], rows[a]["Extra"], rows[a]["ExtraText"]));
        Assert.Equal(("b2", (object?)1.5m, (object?)"uno"), ((string?)rows[b]["Name"], rows[b]["Extra"], rows[b]["ExtraText"]));
        Assert.Equal(("c", (object?)-2.25m, (object?)"dos"), ((string?)rows[c]["Name"], rows[c]["Extra"], rows[c]["ExtraText"]));
    }

    // (b) Texto que crece. SqlExpandStringColumnsIntegrationTests ya comprueba que la columna pasa a
    // NVARCHAR(MAX); aquí, el lado de los datos: una tabla de una versión antigua con NVARCHAR(20)
    // conserva lo que tenía y acepta después valores de más de 4.000 caracteres.
    [SqlFact]
    public async Task A_text_column_created_with_a_fixed_length_keeps_its_data_and_takes_longer_values()
    {
        var entity = Table("growtext");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        await ExecAsync($"CREATE TABLE [{Schema}].[{entity}] ([Id] UNIQUEIDENTIFIER NOT NULL, [SinkModifiedOn] DATETIME2(7) NULL, [Name] NVARCHAR(20) NULL);"
            + $"INSERT INTO [{Schema}].[{entity}] VALUES ('{a}', '2026-06-01', N'veinte-caracteres-ñ');");

        var longer = string.Concat(Enumerable.Repeat("😀ñ", 3_000));
        var bRow = Simple(b, T2, longer);
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, SimpleSchema(entity), [Simple(a, T1, "veinte-caracteres-ñ"), bRow], delta: [bRow]));

        Assert.Equal(-1, (await ColumnsAsync(entity))["Name"].Length);
        var rows = await ReadTableAsync(entity, "Name");
        Assert.Equal("veinte-caracteres-ñ", rows[a]["Name"]);
        Assert.Equal(longer, rows[b]["Name"]);
    }

    // (c) Columna que desaparece del origen. La columna se queda en la tabla, nadie la vuelve a escribir
    // (las filas que el MERGE actualiza conservan el valor viejo y las nuevas quedan con NULL) y el job
    // acaba Ok sin ningún aviso en su línea de tiempo; la tabla queda marcada en el estado (página
    // Tablas) con la columna que el origen no envía.
    [SqlFact]
    public async Task A_column_that_disappears_from_the_source_stays_in_the_table_with_stale_values_no_warning_and_a_mark()
    {
        var entity = Table("dropcol");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Vanished", SqlType = "NVARCHAR(MAX)" });
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1,
            [Simple(a, T1, "a", ("Vanished", "viejo-a")), Simple(b, T1, "b", ("Vanished", "viejo-b"))]));

        var v2 = SimpleSchema(entity);
        var aNew = Simple(a, T2, "a2");
        var cNew = Simple(c, T2, "c");
        var j2 = await RunAsync(entity, JobType.Incremental, v2, [aNew, Simple(b, T1, "b"), cNew], delta: [aNew, cNew]);
        AssertSqlDone(j2);

        Assert.Contains("Vanished", (await ColumnsAsync(entity)).Keys);
        var rows = await ReadTableAsync(entity, "Name", "Vanished");
        Assert.Equal(("a2", "viejo-a"), ((string?)rows[a]["Name"], (string?)rows[a]["Vanished"]));
        Assert.Equal(("b", "viejo-b"), ((string?)rows[b]["Name"], (string?)rows[b]["Vanished"]));
        Assert.Equal(((string?)"c", (string?)null), ((string?)rows[c]["Name"], (string?)rows[c]["Vanished"]));
        Assert.Equal(JobStatus.Running, j2.Status);
        Assert.DoesNotContain(j2.Events, e => e.Level != EventLevel.Info || e.Message.Contains("Vanished", StringComparison.Ordinal));
        AssertMark(entity, null, "Vanished");

        // Una recarga completa (Force: MERGE incondicional + huérfanas) tampoco la toca.
        var j3 = await RunAsync(entity, JobType.Force, v2, [aNew, Simple(b, T3, "b3"), cNew]);
        AssertSqlDone(j3);
        rows = await ReadTableAsync(entity, "Name", "Vanished");
        Assert.Equal(("b3", "viejo-b"), ((string?)rows[b]["Name"], (string?)rows[b]["Vanished"]));
        AssertMark(entity, null, "Vanished");
    }

    // (d.1) Cambio de tipo en el origen hacia uno que SQL convierte implícitamente con pérdida:
    // la columna sigue con su tipo (EnsureTableAsync solo añade columnas o amplía texto) y el MERGE
    // convierte. INT → DECIMAL: 12.75 queda como 12. El job acaba Ok, pero en cada corrida avisa (un
    // Warning por tabla, antes del MERGE) y la tabla queda marcada en el estado.
    [SqlFact]
    public async Task A_type_change_to_decimal_on_an_int_column_truncates_with_a_warning_on_every_run_and_a_mark()
    {
        var entity = Table("int2dec");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "INT" });
        var j1 = await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a", ("Qty", 1L))]);
        AssertSqlDone(j1);
        AssertNoColumnDrift(j1, entity);

        var v2 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "DECIMAL(38,6)" });
        var aNew = Simple(a, T2, "a", ("Qty", 12.75m));
        var bNew = Simple(b, T2, "b", ("Qty", -0.5m));
        for (var run = 0; run < 2; run++)
        {
            var job = await RunAsync(entity, JobType.Incremental, v2, [aNew, bNew], delta: [aNew, bNew]);
            AssertSqlDone(job);
            // El Warning no cambia el estado del job: la etapa SQL lo deja como estaba (Running, sigue la conciliación).
            Assert.Equal(JobStatus.Running, job.Status);

            var warning = Assert.Single(job.Events, e => e.Level != EventLevel.Info);
            Assert.Equal((EventLevel.Warning, "Event.Sql.ColumnTypeMismatch"), (warning.Level, warning.MessageKey));
            Assert.Contains("Qty (INT → DECIMAL(38,6))", warning.Message, StringComparison.Ordinal);
            Assert.True(job.Events.IndexOf(warning) < job.Events.FindIndex(e => e.MessageKey == "Event.Sql.EntityMergedDelta"));
            AssertMark(entity, "Qty INT DECIMAL(38,6)", null);
        }

        Assert.Equal("int", (await ColumnsAsync(entity))["Qty"].Type);
        var rows = await ReadTableAsync(entity, "Qty");
        Assert.Equal(12, rows[a]["Qty"]);
        Assert.Equal(0, rows[b]["Qty"]);
    }

    // (d.2) Cambio de tipo hacia uno que SQL no puede convertir: BIGINT → texto no numérico. La tabla
    // falla en cada corrida (error de conversión en el MERGE) hasta que alguien cambie la columna a
    // mano; las demás filas del lote tampoco entran. El aviso del tipo distinto va justo antes del
    // error, y la marca queda aunque el MERGE falle.
    [SqlFact]
    public async Task A_type_change_to_text_on_a_bigint_column_warns_and_fails_the_table_on_every_run_and_keeps_the_mark()
    {
        var entity = Table("big2text");
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Code", SqlType = "BIGINT" });
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a", ("Code", 7L))]));

        var v2 = SimpleSchema(entity, new CdmAttribute { Name = "Code", SqlType = "NVARCHAR(MAX)" });
        var aNew = Simple(a, T2, "a2", ("Code", "ABC-1"));
        var bNew = Simple(b, T2, "b", ("Code", "123"));
        for (var run = 0; run < 2; run++)
        {
            var job = await RunAsync(entity, JobType.Incremental, v2, [aNew, bNew], delta: [aNew, bNew]);

            Assert.Equal("error", job.StageStatus["sql"]);
            Assert.Equal(JobStatus.Error, job.Status);
            var failed = job.Events.FindIndex(e => e.MessageKey == "Event.Sql.EntityFailed" && e.Message.Contains("nvarchar to bigint", StringComparison.Ordinal));
            var warning = job.Events.FindIndex(e => e.Level == EventLevel.Warning && e.MessageKey == "Event.Sql.ColumnTypeMismatch");
            Assert.True(warning >= 0 && failed > warning, $"Aviso en {warning}, error en {failed}.");
            Assert.Contains("Code (BIGINT → NVARCHAR(MAX))", job.Events[warning].Message, StringComparison.Ordinal);
            AssertMark(entity, "Code BIGINT NVARCHAR(MAX)", null);
        }

        Assert.Equal("bigint", (await ColumnsAsync(entity))["Code"].Type);
        var rows = await ReadTableAsync(entity, "Name", "Code");
        Assert.Single(rows);
        Assert.Equal(("a", (object?)7L), ((string?)rows[a]["Name"], rows[a]["Code"]));
    }

    // (e) La marca se quita en la siguiente carga de la tabla una vez que cuadra con el origen: cuando alguien
    // cambia el tipo de la columna en SQL, y cuando borra la columna que el origen ya no envía.
    [SqlFact]
    public async Task The_mark_goes_away_when_the_sql_type_matches_again_and_when_the_column_is_dropped()
    {
        var entity = Table("driftfix");
        var a = Guid.NewGuid();
        var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "INT" }, new CdmAttribute { Name = "Vanished", SqlType = "NVARCHAR(MAX)" });
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a", ("Qty", 1L), ("Vanished", "x"))]));

        var v2 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "DECIMAL(38,6)" });
        var row = Simple(a, T2, "a", ("Qty", 1.5m));
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v2, [row], delta: [row]));
        AssertMark(entity, "Qty INT DECIMAL(38,6)", "Vanished");

        await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] ALTER COLUMN [Qty] DECIMAL(38,6) NULL;");
        var j3 = await RunAsync(entity, JobType.Incremental, v2, [row], delta: [row]);
        AssertSqlDone(j3);
        Assert.DoesNotContain(j3.Events, e => e.Level != EventLevel.Info);
        AssertMark(entity, null, "Vanished");

        await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] DROP COLUMN [Vanished];");
        var j4 = await RunAsync(entity, JobType.Incremental, v2, [row], delta: [row]);
        AssertNoColumnDrift(j4, entity);
    }

    // (f) La marca se guarda aunque la etapa no tenga otra cosa que escribir en el estado (la tabla no
    // estaba pendiente de SQL), y solo cuando cambia: con la misma marca el fichero no se reescribe.
    [SqlFact]
    public async Task The_mark_is_saved_only_when_it_changes()
    {
        var entity = Table("driftsave");
        var a = Guid.NewGuid();
        var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "INT" });
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a", ("Qty", 1L))]));

        var v2 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "DECIMAL(38,6)" });
        var row = Simple(a, T2, "a", ("Qty", 2m));
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v2, [row], pending: false));
        AssertMark(entity, "Qty INT DECIMAL(38,6)", null);

        var statePath = Directory.GetFiles(_dataDir, "pipeline_state.json", SearchOption.AllDirectories).Single();
        var before = (File.GetLastWriteTimeUtc(statePath), await File.ReadAllTextAsync(statePath));
        await Task.Delay(50);
        var same = await RunAsync(entity, JobType.Incremental, v2, [row], pending: false);
        AssertSqlDone(same);
        Assert.Contains(same.Events, e => e.MessageKey == "Event.Sql.ColumnTypeMismatch");
        Assert.Equal(before, (File.GetLastWriteTimeUtc(statePath), await File.ReadAllTextAsync(statePath)));

        await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] ALTER COLUMN [Qty] DECIMAL(38,6) NULL;");
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, v2, [row], pending: false));
        AssertMark(entity, null, null);
    }

    // (g) La marca solo se recalcula cuando la etapa SQL carga la tabla. Un re-sync la carga sin
    // esperar a que el origen traiga cambios (Reload es el de Tablas; Conciliación ofrece también
    // Remerge): con la columna sin corregir conserva la marca y vuelve a avisar; corregida, la quita.
    [SqlFact]
    public async Task A_resync_keeps_the_mark_while_the_column_is_wrong_and_clears_it_once_fixed()
    {
        foreach (var mode in new[] { ResyncMode.Reload, ResyncMode.Remerge })
        {
            var entity = Table($"drift{mode}".ToLowerInvariant());
            var a = Guid.NewGuid();
            var v1 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "INT" });
            AssertSqlDone(await RunAsync(entity, JobType.Incremental, v1, [Simple(a, T1, "a", ("Qty", 1L))]));

            var v2 = SimpleSchema(entity, new CdmAttribute { Name = "Qty", SqlType = "DECIMAL(38,6)" });
            var row = Simple(a, T2, "a", ("Qty", 2m));
            AssertSqlDone(await RunAsync(entity, JobType.Incremental, v2, [row], delta: [row]));
            AssertMark(entity, "Qty INT DECIMAL(38,6)", null);

            var stillWrong = await RunAsync(entity, JobType.ResyncTable, v2, [row], pending: false, resync: mode);
            AssertSqlDone(stillWrong);
            Assert.Contains(stillWrong.Events, e => e.MessageKey == "Event.Sql.ColumnTypeMismatch");
            AssertMark(entity, "Qty INT DECIMAL(38,6)", null);

            await ExecAsync($"ALTER TABLE [{Schema}].[{entity}] ALTER COLUMN [Qty] DECIMAL(38,6) NULL;");
            AssertMark(entity, "Qty INT DECIMAL(38,6)", null);

            var corrected = await RunAsync(entity, JobType.ResyncTable, v2, [row], pending: false, resync: mode);
            AssertSqlDone(corrected);
            AssertNoColumnDrift(corrected, entity);
        }
    }

    // ---- 3. Volumen por encima del lote ----

    // Primera carga de más de dos lotes y luego un incremental cuyo delta lleva más de un lote de
    // actualizaciones y de borrados (IsDelete) más altas nuevas; después, una recarga (Force) con
    // MERGE incondicional por lotes y borrado de huérfanas.
    [SqlFact]
    public async Task Loads_and_merges_above_the_batch_size_with_updates_inserts_and_deletes()
    {
        var entity = Table("volume");
        var schema = SimpleSchema(entity, new CdmAttribute { Name = "Amount", SqlType = "DECIMAL(38,6)" });
        var batch = SqlMergeExecutor.BatchSize;
        var initial = 2 * batch + 5_000;     // 45.000
        var updates = batch + 1_000;         // 21.000: más de un lote de MERGE
        var deletes = batch + 500;           // 20.500: más de un lote de borrados
        var inserts = 2_500;
        var ids = Enumerable.Range(0, initial + inserts).Select(_ => Guid.NewGuid()).ToArray();
        Dictionary<string, object?> Row(int i, DateTimeOffset wm, string name) => Simple(ids[i], wm, name, ("Amount", i + 0.125m));

        var loaded = Enumerable.Range(0, initial).Select(i => Row(i, T1, $"r{i}")).ToList();
        var j1 = await RunAsync(entity, JobType.Incremental, schema, loaded);
        AssertSqlDone(j1);
        Assert.Equal(initial, await CountAsync(entity));

        var delta = Enumerable.Range(0, updates).Select(i => Row(i, T2, $"u{i}"))
            .Concat(Enumerable.Range(updates, deletes).Select(i => DeleteRow(ids[i], T2)))
            .Concat(Enumerable.Range(initial, inserts).Select(i => Row(i, T2, $"n{i}")))
            .ToList();
        var consolidated = delta.Concat(Enumerable.Range(updates + deletes, initial - updates - deletes).Select(i => Row(i, T1, $"r{i}"))).ToList();
        var j2 = await RunAsync(entity, JobType.Incremental, schema, consolidated, delta: delta);
        AssertSqlDone(j2);
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.EntityMergedDelta" && e.Message.Contains($"merged {updates + inserts} (delta)", StringComparison.Ordinal));

        var expected = initial - deletes + inserts;
        Assert.Equal(expected, await CountAsync(entity));
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.SourceDeletesApplied" && e.Message.Contains($"{deletes} fila", StringComparison.Ordinal));
        var rows = await ReadTableAsync(entity, "Name", "Amount");
        foreach (var i in new[] { 0, batch - 1, batch, updates - 1 })
        {
            Assert.Equal(($"u{i}", (object?)(i + 0.125m)), ((string?)rows[ids[i]]["Name"], rows[ids[i]]["Amount"]));
        }

        foreach (var i in new[] { updates, updates + batch, updates + deletes - 1 })
        {
            Assert.False(rows.ContainsKey(ids[i]));
        }

        foreach (var i in new[] { updates + deletes, initial - 1 })
        {
            Assert.Equal($"r{i}", rows[ids[i]]["Name"]);
        }

        foreach (var i in new[] { initial, initial + inserts - 1 })
        {
            Assert.Equal(($"n{i}", (object?)(i + 0.125m)), ((string?)rows[ids[i]]["Name"], rows[ids[i]]["Amount"]));
        }

        // Recarga: el consolidado sin las borradas y con otro nombre en todas; además una fila que
        // solo está en SQL (huérfana) tiene que desaparecer.
        var orphan = Guid.NewGuid();
        await ExecAsync($"INSERT INTO [{Schema}].[{entity}] ([Id], [Name]) VALUES ('{orphan}', N'huérfana');");
        var reload = rows.Keys.Select(id => Simple(id, T3, "f")).ToList();
        var j3 = await RunAsync(entity, JobType.Force, schema, reload);
        AssertSqlDone(j3);
        Assert.Equal(expected, await CountAsync(entity));
        rows = await ReadTableAsync(entity, "Name", "Amount");
        Assert.False(rows.ContainsKey(orphan));
        Assert.All(rows.Values, r => Assert.Equal("f", r["Name"]));
        // El MERGE incondicional también reescribe a NULL lo que el consolidado ya no trae.
        Assert.All(rows.Values, r => Assert.Null(r["Amount"]));
    }

    // ---- 4. Borrados y duplicados ----

    // Lo que deja el ingest de un snapshot con dos o más versiones del mismo Id (el consolidador
    // elige la ganadora por SinkModifiedOn y, a igual SinkModifiedOn, por versionnumber) y con la
    // fila de borrado de otro Id junto a una versión anterior suya: en SQL queda la versión más
    // reciente y el Id borrado desaparece.
    [SqlFact]
    public async Task Two_versions_of_an_id_in_one_batch_leave_the_newest_and_a_delete_row_removes_its_id()
    {
        var entity = Table("dupes");
        var schema = SimpleSchema(entity, new CdmAttribute { Name = "versionnumber", SqlType = "BIGINT" });
        Guid x = Guid.NewGuid(), y = Guid.NewGuid(), z = Guid.NewGuid(), keep = Guid.NewGuid();
        Dictionary<string, object?> V(Guid id, DateTimeOffset wm, long? version, string name) => Simple(id, wm, name, ("versionnumber", version));

        var previous = await ParquetBytesAsync(schema, [V(x, T1, 1, "x1"), V(y, T1, 1, "y1"), V(z, T1, 1, "z1"), V(keep, T1, 1, "k1")]);
        AssertSqlDone(await RunAsync(entity, JobType.Incremental, schema, previous));

        // Un snapshot nuevo: X en dos versiones (la nueva no va primero), Y en tres con el mismo
        // SinkModifiedOn, y Z borrado en F&O junto a una versión anterior a su borrado.
        var snapshot = await ParquetBytesAsync(schema,
        [
            V(x, T2, 1, "x-vieja"), V(x, T3, 1, "x-nueva"), V(x, T2.AddHours(1), 9, "x-media"),
            V(y, T2, 5, "y-5"), V(y, T2, 9, "y-9"), V(y, T2, 7, "y-7"),
            V(z, T2.AddHours(-1), 3, "z-antes-del-borrado"), DeleteRow(z, T2),
        ]);

        // Como IngestExecutor: el consolidado nuevo (snapshot + consolidado previo) y el delta (solo
        // el snapshot, compitiendo con el consolidado previo).
        var consolidated = await ConsolidateAsync(schema, [snapshot, previous]);
        var delta = await ConsolidateAsync(schema, [snapshot], keyOnly: [previous]);

        var j2 = await RunAsync(entity, JobType.Incremental, schema, consolidated, delta);
        AssertSqlDone(j2);

        var rows = await ReadTableAsync(entity, "Name", "versionnumber");
        Assert.Equal(3, rows.Count);
        Assert.Equal(("x-nueva", (object?)1L), ((string?)rows[x]["Name"], rows[x]["versionnumber"]));
        Assert.Equal(("y-9", (object?)9L), ((string?)rows[y]["Name"], rows[y]["versionnumber"]));
        Assert.Equal("k1", rows[keep]["Name"]);
        Assert.False(rows.ContainsKey(z));
        Assert.Contains(j2.Events, e => e.MessageKey == "Event.Sql.SourceDeletesApplied");
    }

    // La etapa SQL confía en que el consolidador ya dejó un Id por fila: el MERGE no elige entre
    // duplicados. Con dos filas del mismo Id en un lote, la tabla falla (no gana ninguna en
    // silencio): 8672 si el Id ya está en la tabla, 2601 (índice único UX_Sluice_Id) si es nuevo.
    [SqlFact]
    public async Task The_merge_rejects_two_rows_with_the_same_id_in_one_batch_instead_of_picking_one()
    {
        var entity = Table("rawdupes");
        var schema = SimpleSchema(entity);
        Guid existing = Guid.NewGuid(), fresh = Guid.NewGuid();
        var merge = new SqlMergeExecutor();
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await merge.EnsureTableAsync(conn, Schema, entity, schema, SqlServerVersion.SqlServer2022);
        Assert.True(await merge.EnsureUniqueIdIndexAsync(conn, Schema, entity));
        await merge.MergeEntityAsync(conn, Schema, entity, schema, [Simple(existing, T1, "t")], SqlServerVersion.SqlServer2022, MergeMode.Upsert);

        foreach (var mode in new[] { MergeMode.Upsert, MergeMode.UpsertNewer })
        {
            var matched = await Assert.ThrowsAsync<SqlException>(() => merge.MergeEntityAsync(conn, Schema, entity, schema,
                [Simple(existing, T2, "a"), Simple(existing, T3, "b")], SqlServerVersion.SqlServer2022, mode));
            Assert.Equal(8672, matched.Number);

            var unmatched = await Assert.ThrowsAsync<SqlException>(() => merge.MergeEntityAsync(conn, Schema, entity, schema,
                [Simple(fresh, T2, "a"), Simple(fresh, T3, "b")], SqlServerVersion.SqlServer2022, mode));
            Assert.Equal(2601, unmatched.Number);
        }

        var rows = await ReadTableAsync(entity, "Name");
        Assert.Equal("t", Assert.Single(rows).Value["Name"]);
    }

    // ---- Ayudantes ----

    private string Table(string name)
    {
        var table = $"stg_{_suffix}_{name}";
        _tables.Add(table);
        return table;
    }

    private static CdmEntitySchema SimpleSchema(string entity, params CdmAttribute[] extra) => new()
    {
        EntityName = entity,
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
            new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(MAX)" },
            .. extra,
        ],
    };

    private static Dictionary<string, object?> Simple(Guid id, DateTimeOffset wm, string name, params (string Column, object? Value)[] extra)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Id"] = id, ["SinkModifiedOn"] = wm, ["Name"] = name };
        foreach (var (column, value) in extra)
        {
            row[column] = value;
        }

        return row;
    }

    // Fila de borrado de Synapse Link: IsDelete = True y el cuerpo vacío.
    private static Dictionary<string, object?> DeleteRow(Guid id, DateTimeOffset wm) =>
        new(StringComparer.OrdinalIgnoreCase) { ["Id"] = id, ["SinkModifiedOn"] = wm, ["IsDelete"] = true };

    private static async Task<byte[]> ParquetBytesAsync(CdmEntitySchema schema, IReadOnlyList<Dictionary<string, object?>> rows)
    {
        using var ms = new MemoryStream();
        await ParquetMaterializer.WriteToStreamAsync(ms, schema, rows);
        return ms.ToArray();
    }

    private static async Task<byte[]> ConsolidateAsync(CdmEntitySchema schema, IReadOnlyList<byte[]> sourcesNewestFirst, IReadOnlyList<byte[]>? keyOnly = null)
    {
        static Func<CancellationToken, Task<Stream>> Open(byte[] bytes) => _ => Task.FromResult<Stream>(new MemoryStream(bytes));
        using var output = new MemoryStream();
        await ParquetConsolidator.ConsolidateAsync([.. sourcesNewestFirst.Select(Open)], schema, output, keyOnlySources: keyOnly?.Select(Open).ToList());
        return output.ToArray();
    }

    private async Task<Job> RunAsync(string entity, JobType type, CdmEntitySchema schema,
        IReadOnlyList<Dictionary<string, object?>> consolidated, IReadOnlyList<Dictionary<string, object?>>? delta = null, bool pending = true,
        ResyncMode? resync = null) =>
        await RunAsync(entity, type, schema, await ParquetBytesAsync(schema, consolidated),
            delta is null ? null : await ParquetBytesAsync(schema, delta), pending, resync);

    // Lo que deja el ingest y lo que hace el worker con la etapa SQL de un job: el consolidado y su
    // schema en el almacén, el delta (si hay) en DATA_DIR, el manifest, la tabla en el estado (como la
    // registra el ingest) y pendiente de SQL con el id de este job, y SqlExecutor contra el SQL de
    // pruebas. Con pending = false la tabla no queda pendiente: la etapa solo guarda el estado si
    // cambia algo más (la marca de columnas). Con resync, la tarea lleva el payload de un re-sync de
    // esa tabla, como la encola OrchestrationService.
    private async Task<Job> RunAsync(string entity, JobType type, CdmEntitySchema schema, byte[] consolidated, byte[]? delta = null, bool pending = true,
        ResyncMode? resync = null)
    {
        var jobId = $"job-{++_runs}";
        var parquetPath = IngestManifestStore.GetConsolidatedBlobPath(_pipelineId, entity);
        var schemaPath = IngestManifestStore.GetConsolidatedSchemaBlobPath(_pipelineId, entity);
        await _parquet.UploadTextAsync(schemaPath, JsonSerializer.Serialize(schema, JsonDefaults.Options));
        await using (var ms = new MemoryStream(consolidated))
        {
            await _parquet.UploadParquetAsync(parquetPath, ms);
        }

        if (delta is not null)
        {
            var deltaPath = _manifests.GetDeltaPath(_pipelineId, jobId, entity);
            Directory.CreateDirectory(Path.GetDirectoryName(deltaPath)!);
            await File.WriteAllBytesAsync(deltaPath, delta);
        }

        if (pending || !_states.GetOrCreate(_pipelineId).Tables.ContainsKey(entity))
        {
            _states.Update(_pipelineId, s => s with
            {
                PendingSql = new Dictionary<string, string> { [entity] = jobId },
                Tables = s.Tables.ContainsKey(entity)
                    ? s.Tables
                    : new Dictionary<string, TableState>(s.Tables, StringComparer.OrdinalIgnoreCase) { [entity] = new TableState() },
            });
        }

        _manifests.Save(new IngestManifest
        {
            JobId = jobId,
            PipelineId = _pipelineId,
            Entities =
            [
                new IngestEntityManifest
                {
                    Entity = entity,
                    ParquetPath = parquetPath,
                    SchemaPath = schemaPath,
                    Snapshot = "2026-06-08T10.00.00Z",
                    HasDelta = delta is not null,
                },
            ],
        });
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = _pipelineId,
            Type = type,
            Status = JobStatus.Running,
            StartedAt = DateTimeOffset.UtcNow,
            CurrentStage = PipelineStage.Sql,
            StageStatus = new Dictionary<string, string> { ["ingest"] = "done", ["sql"] = "pending", ["reconcile"] = "pending" },
        });

        var executor = new SqlExecutor(
            _jobs, _pipelines, _manifests, SqlFactory(), new SqlMergeExecutor(), new ParquetOnlyAdlsFactory(_parquet),
            new AlertService(_options, new SettingsStore(_options), NullLogger<AlertService>.Instance, new OkHttpClientFactory()),
            _options, NullLogger<SqlExecutor>.Instance, stateStore: _states, columns: _columns);
        await executor.ExecuteAsync(new PipelineTask
        {
            Id = $"task-{jobId}-sql",
            JobId = jobId,
            PipelineId = _pipelineId,
            Stage = PipelineStage.Sql,
            Payload = resync is { } mode
                ? new Dictionary<string, object?> { ["jobType"] = type.ToString(), ["entity"] = entity, ["resyncMode"] = mode.ToString() }
                : new Dictionary<string, object?>(),
        });
        return _jobs.Get(jobId)!;
    }

    // SqlExecutor se traga el error de cada tabla: sin esto, un fallo del producto parecería un
    // conteo o un valor mal.
    private static void AssertSqlDone(Job job)
    {
        var errors = job.Events.Where(e => e.Level == EventLevel.Error).Select(e => e.Message).ToList();
        Assert.True(job.StageStatus["sql"] == "done" && errors.Count == 0,
            $"La etapa SQL de {job.Id} no terminó bien ({job.StageStatus["sql"]}): {string.Join(" | ", errors)}");
    }

    // Ni aviso de tipo distinto en el job ni marca en el estado de la tabla.
    private void AssertNoColumnDrift(Job job, string entity)
    {
        Assert.DoesNotContain(job.Events, e => e.MessageKey == "Event.Sql.ColumnTypeMismatch");
        AssertMark(entity, null, null);
    }

    // La marca de la tabla en el estado guardado: "columna tipoSQL tipoOrigen; ..." y "col1, col2".
    private void AssertMark(string entity, string? typeMismatches, string? notInSource)
    {
        var table = new PipelineStateStore(_options).GetOrCreate(_pipelineId).Tables[entity];
        Assert.Equal(typeMismatches, table.TypeMismatches is null ? null : string.Join("; ", table.TypeMismatches.Select(m => $"{m.Column} {m.SqlType} {m.SourceType}")));
        Assert.Equal(notInSource, table.ColumnsNotInSource is null ? null : string.Join(", ", table.ColumnsNotInSource));
    }

    private SqlConnectionFactory SqlFactory()
    {
        if (_connections.GetById("dst-1") is null)
        {
            _connections.Save(new Connection
            {
                Id = "dst-1",
                Name = "SQL",
                Role = ConnectionRole.Destination,
                Type = "sqlserver",
                Config = SqlTestConnections.Fields(SqlFactAttribute.RequireConnectionString()),
            });
        }

        return new SqlConnectionFactory(new ConnectionResolver(_connections, _protector));
    }

    // Compara cada columna de cada fila esperada con lo que hay en la tabla.
    private static async Task AssertTableMatchesAsync(string entity, CdmEntitySchema schema, IReadOnlyList<Dictionary<string, object?>> expected)
    {
        var columns = schema.Attributes.Select(a => a.Name).Where(n => n is not "Id").ToArray();
        var actual = await ReadTableAsync(entity, columns);
        Assert.Equal(expected.Count, actual.Count);
        foreach (var row in expected)
        {
            var id = (Guid)row["Id"]!;
            Assert.True(actual.ContainsKey(id), $"Falta la fila {id}.");
            foreach (var column in columns)
            {
                var want = row.TryGetValue(column, out var v) ? v : null;
                var got = actual[id][column];
                Assert.True(SameValue(want, got),
                    $"{entity}.{column} de {id}: esperado {Show(want)}, en la tabla {Show(got)}.");
            }
        }
    }

    private static bool SameValue(object? expected, object? actual) => (expected, actual) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (DateTimeOffset e, DateTimeOffset a) => e.UtcTicks == a.UtcTicks,
        (DateTimeOffset e, DateTime a) => e.UtcDateTime.Ticks == a.Ticks,
        (long e, short a) => e == a,
        (long e, int a) => e == a,
        (long e, long a) => e == a,
        (decimal e, decimal a) => e == a,
        (double e, double a) => e.Equals(a),
        _ => expected.Equals(actual),
    };

    private static string Show(object? value) => value switch
    {
        null => "NULL",
        string s when s.Length > 40 => $"\"{s[..40]}…\" ({s.Length} car.)",
        string s => $"\"{s}\"",
        DateTimeOffset dto => dto.ToString("O"),
        DateTime dt => dt.ToString("O"),
        double d => d.ToString("R"),
        _ => $"{value} ({value.GetType().Name})",
    };

    // Las columnas pedidas de cada fila, por Id. DBNull llega como null.
    private static async Task<Dictionary<Guid, Dictionary<string, object?>>> ReadTableAsync(string entity, params string[] columns)
    {
        var rows = new Dictionary<Guid, Dictionary<string, object?>>();
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT [Id], {string.Join(", ", columns.Select(c => $"[{c}]"))} FROM [{Schema}].[{entity}];";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < columns.Length; i++)
            {
                row[columns[i]] = reader.IsDBNull(i + 1) ? null : reader.GetValue(i + 1);
            }

            rows[reader.GetGuid(0)] = row;
        }

        return rows;
    }

    private static async Task<Dictionary<string, (string Type, int? Length, bool Nullable)>> ColumnsAsync(string entity)
    {
        var columns = new Dictionary<string, (string, int?, bool)>(StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COLUMN_NAME, DATA_TYPE, CHARACTER_MAXIMUM_LENGTH, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @s AND TABLE_NAME = @t";
        cmd.Parameters.AddWithValue("@s", Schema);
        cmd.Parameters.AddWithValue("@t", entity);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns[reader.GetString(0)] = (reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3) == "YES");
        }

        return columns;
    }

    private static async Task<long> CountAsync(string entity)
    {
        await using var conn = new SqlConnection(SqlFactAttribute.RequireConnectionString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(1) FROM [{Schema}].[{entity}];";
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

    private sealed class ParquetOnlyAdlsFactory(IParquetStore store) : IAdlsClientFactory
    {
        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(store);

        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult((true, "ok"));
    }

    private sealed class OkHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new OkHandler());

        private sealed class OkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
