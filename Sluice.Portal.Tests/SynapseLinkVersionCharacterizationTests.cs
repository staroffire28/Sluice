using Sluice.Portal.Models;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Casos del CSV incremental de Synapse Link para F&O en la consolidación y el conteo:
//   - versionnumber (= sysrowversion en F&O) desempata versiones de un mismo Id con igual
//     SinkModifiedOn.
//   - las filas de borrado (IsDelete = True, cuerpo vacío) se conservan en el consolidado como
//     una versión más; qué se hace con ellas en SQL lo decide Pipeline.DeleteMode (contrato A.8).
public class SynapseLinkVersionCharacterizationTests
{
    private const string Id = "55555555-5555-5555-5555-555555555555";

    private static readonly CdmEntitySchema Schema = new()
    {
        EntityName = "custtable",
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "Name", SqlType = "NVARCHAR(MAX)" },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            new CdmAttribute { Name = "versionnumber", SqlType = "BIGINT" },
            new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
        ],
    };

    private static Dictionary<string, object?> Row(string? name, string wm, long version, bool? isDelete = null) => new()
    {
        ["Id"] = Guid.Parse(Id),
        ["Name"] = name,
        ["SinkModifiedOn"] = DateTimeOffset.Parse(wm),
        ["versionnumber"] = version,
        ["IsDelete"] = isDelete,
    };

    private static async Task<byte[]> ParquetBytes(params Dictionary<string, object?>[] rows)
    {
        using var ms = new MemoryStream();
        await ParquetMaterializer.WriteToStreamAsync(ms, Schema, rows);
        return ms.ToArray();
    }

    private static async Task<IReadOnlyList<Dictionary<string, object?>>> ConsolidateAsync(params byte[][] sourcesNewestFirst)
    {
        using var output = new MemoryStream();
        var sources = sourcesNewestFirst
            .Select(b => (Func<CancellationToken, Task<Stream>>)(_ => Task.FromResult<Stream>(new MemoryStream(b))))
            .ToList();
        await ParquetConsolidator.ConsolidateAsync(sources, Schema, output);
        output.Position = 0;
        return await ParquetMaterializer.ReadFromStreamAsync(output, Schema);
    }

    // Dos versiones del mismo Id en el mismo snapshot con el mismo SinkModifiedOn: desempata
    // versionnumber (Microsoft: última versión por versionnumber + SinkModifiedOn), no el orden
    // de lectura.
    [Fact]
    public async Task Same_watermark_in_one_snapshot_keeps_the_highest_versionnumber()
    {
        var snapshot = await ParquetBytes(
            Row("v100", "2026-10-01T10:00:00Z", 100),
            Row("v200", "2026-10-01T10:00:00Z", 200));

        var row = Assert.Single(await ConsolidateAsync(snapshot));

        Assert.Equal("v200", row["Name"]);
        Assert.Equal(200L, row["versionnumber"]);
    }

    // El SinkModifiedOn manda sobre versionnumber: solo desempata cuando los watermarks coinciden.
    [Fact]
    public async Task A_newer_watermark_wins_over_a_higher_versionnumber()
    {
        var snapshot = await ParquetBytes(
            Row("newer", "2026-10-01T11:00:00Z", 100),
            Row("older", "2026-10-01T10:00:00Z", 200));

        var row = Assert.Single(await ConsolidateAsync(snapshot));

        Assert.Equal("newer", row["Name"]);
    }

    // Snapshot viejo con la fila completa y snapshot nuevo con la fila de borrado: la de borrado
    // gana por SinkModifiedOn y el consolidado se queda con IsDelete = true y el cuerpo a null.
    [Fact]
    public async Task Delete_row_wins_and_leaves_the_business_columns_null()
    {
        var older = await ParquetBytes(Row("Contoso", "2026-10-01T10:00:00Z", 100, isDelete: false));
        var newer = await ParquetBytes(Row(null, "2026-10-02T10:00:00Z", 200, isDelete: true));

        var row = Assert.Single(await ConsolidateAsync(newer, older));

        Assert.Equal(true, row["IsDelete"]);
        Assert.Null(row["Name"]);
    }

    // Delta de un incremental: el consolidado compite solo por claves. Una versión anterior de un Id
    // que ya está borrado en el consolidado pierde y no se emite (no "resucita" en SQL).
    [Fact]
    public async Task Key_only_sources_keep_a_stale_version_of_a_deleted_id_out_of_the_delta()
    {
        var consolidated = await ParquetBytes(Row(null, "2026-10-02T10:00:00Z", 200, isDelete: true));
        var snapshot = await ParquetBytes(Row("Contoso (vieja)", "2026-10-01T10:00:00Z", 100, isDelete: false));
        static Func<CancellationToken, Task<Stream>> Open(byte[] b) => _ => Task.FromResult<Stream>(new MemoryStream(b));

        using var output = new MemoryStream();
        var result = await ParquetConsolidator.ConsolidateAsync([Open(snapshot)], Schema, output, keyOnlySources: [Open(consolidated)]);

        Assert.Equal(0, result.Rows);
    }

    // El resultado de la consolidación separa cuántas de las filas escritas son de borrado.
    [Fact]
    public async Task Consolidation_counts_the_delete_rows_it_keeps()
    {
        var snapshot = await ParquetBytes(Row(null, "2026-10-02T10:00:00Z", 200, isDelete: true));
        var other = new Dictionary<string, object?>
        {
            ["Id"] = Guid.Parse("66666666-6666-6666-6666-666666666666"),
            ["Name"] = "Fabrikam",
            ["SinkModifiedOn"] = DateTimeOffset.Parse("2026-10-02T10:00:00Z"),
            ["versionnumber"] = 300L,
            ["IsDelete"] = false,
        };
        var older = await ParquetBytes(other);

        using var output = new MemoryStream();
        var sources = new[] { snapshot, older }
            .Select(b => (Func<CancellationToken, Task<Stream>>)(_ => Task.FromResult<Stream>(new MemoryStream(b))))
            .ToList();
        var result = await ParquetConsolidator.ConsolidateAsync(sources, Schema, output);

        Assert.Equal(2, result.Rows);
        Assert.Equal(1, result.DeleteRows);
    }

    // Con excludeDeleteRows el conteo (reconcile) no cuenta las filas de borrado; sin él, el footer.
    [Fact]
    public async Task Row_count_can_exclude_delete_rows()
    {
        var bytes = await ParquetBytes(
            Row("Contoso", "2026-10-01T10:00:00Z", 100, isDelete: false),
            Row(null, "2026-10-02T10:00:00Z", 200, isDelete: true),
            Row("Sin marca", "2026-10-01T10:00:00Z", 100));

        Assert.Equal(3, await ParquetMaterializer.CountRowsAsync(new MemoryStream(bytes)));
        Assert.Equal(2, await ParquetMaterializer.CountRowsAsync(new MemoryStream(bytes), excludeDeleteRows: true));
    }

    // Los pipelines guardados antes de existir el ajuste no traen la clave: quedan en Delete.
    [Fact]
    public void A_pipeline_saved_without_delete_mode_defaults_to_delete()
    {
        const string json = """{"id":"pipe-a","name":"A","sourceId":"src","destinationId":"dst","enabled":true}""";

        var pipeline = System.Text.Json.JsonSerializer.Deserialize<Pipeline>(json, Sluice.Portal.Services.JsonDefaults.Options)!;

        Assert.Equal(DeleteMode.Delete, pipeline.DeleteMode);
    }

    // La fila de borrado del CSV (solo Id, SinkModifiedOn, versionnumber e IsDelete) se lee con
    // la marca intacta: el flag no se pierde en la coerción de tipos.
    [Fact]
    public async Task Csv_delete_row_keeps_the_IsDelete_flag()
    {
        var csv = $"{Id},,2026-10-02T10:00:00Z,200,True";

        var rows = new List<Dictionary<string, object?>>();
        await foreach (var r in CsvEntityReader.ReadRowsAsync(Lines(csv), Schema))
        {
            rows.Add(r);
        }

        var row = Assert.Single(rows);
        Assert.Equal(true, row["IsDelete"]);
        Assert.Null(row["Name"]);
        Assert.Equal(200L, row["versionnumber"]);
    }

    // Si el model.json tipa IsDelete como texto, el valor llega como "True" y se reconoce igual.
    [Theory]
    [InlineData("True", true)]
    [InlineData("true", true)]
    [InlineData("1", true)]
    [InlineData("False", false)]
    [InlineData("0", false)]
    public void IsDelete_typed_as_text_is_recognized(string raw, bool expected)
    {
        var value = CsvEntityReader.CoerceValue(raw, "NVARCHAR(MAX)");

        Assert.Equal(expected, DeleteRows.IsDeleteRow(new Dictionary<string, object?> { ["IsDelete"] = value }));
    }

    private static async IAsyncEnumerable<string> Lines(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            yield return line.TrimEnd('\r');
        }

        await Task.CompletedTask;
    }
}
