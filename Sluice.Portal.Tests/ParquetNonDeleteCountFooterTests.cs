using Parquet;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// El recuento sin borrados de F&O va en el footer del consolidado: el reconcile lo lee sin recorrer la
// columna IsDelete de cada row group (en ADLS, un GET por row group). Un parquet sin ese metadato
// (anterior al cambio) se sigue contando como antes.
public sealed class ParquetNonDeleteCountFooterTests
{
    private static readonly CdmEntitySchema Schema = new()
    {
        EntityName = "account",
        Attributes =
        [
            new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
            new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
            new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
        ],
    };

    [Fact]
    public async Task The_consolidated_carries_its_non_delete_count_in_the_footer()
    {
        var source = await WriteAsync(Rows(live: 3, deleted: 2));
        using var output = new MemoryStream();

        await ParquetConsolidator.ConsolidateAsync([_ => Task.FromResult<Stream>(new MemoryStream(source))], Schema, output, batchSize: 2);

        output.Position = 0;
        await using (var reader = await ParquetReader.CreateAsync(output, leaveStreamOpen: true))
        {
            Assert.Equal("3", reader.CustomMetadata[ParquetMaterializer.NonDeleteRowsKey]);
        }

        output.Position = 0;
        Assert.Equal(3, await ParquetMaterializer.CountRowsAsync(output, excludeDeleteRows: true));
        output.Position = 0;
        Assert.Equal(5, await ParquetMaterializer.CountRowsAsync(output));
    }

    // Con el metadato, el recuento sin borrados sale del footer y no de la columna: aquí el footer dice
    // otra cosa que las filas a propósito, para ver que no se recorren.
    [Fact]
    public async Task Counting_without_deletes_reads_only_the_footer_when_it_is_there()
    {
        using var stream = new MemoryStream();
        await ParquetMaterializer.WriteStreamingAsync(stream, Schema, Batches(Rows(live: 3, deleted: 2)),
            metadata: () => new() { [ParquetMaterializer.NonDeleteRowsKey] = "99" });

        stream.Position = 0;
        Assert.Equal(99, await ParquetMaterializer.CountRowsAsync(stream, excludeDeleteRows: true));
    }

    [Fact]
    public async Task A_parquet_without_the_footer_value_is_counted_from_the_isdelete_column()
    {
        var bytes = await WriteAsync(Rows(live: 3, deleted: 2));

        Assert.Equal(3, await ParquetMaterializer.CountRowsAsync(new MemoryStream(bytes), excludeDeleteRows: true));
    }

    private static List<Dictionary<string, object?>> Rows(int live, int deleted)
    {
        var at = DateTimeOffset.Parse("2026-06-08T10:00:00Z");
        return
        [
            .. Enumerable.Range(0, live).Select(_ => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = at, ["IsDelete"] = false }),
            .. Enumerable.Range(0, deleted).Select(_ => new Dictionary<string, object?> { ["Id"] = Guid.NewGuid(), ["SinkModifiedOn"] = at, ["IsDelete"] = true }),
        ];
    }

    private static async Task<byte[]> WriteAsync(List<Dictionary<string, object?>> rows)
    {
        using var stream = new MemoryStream();
        await ParquetMaterializer.WriteToStreamAsync(stream, Schema, rows);
        return stream.ToArray();
    }

    private static async IAsyncEnumerable<IReadOnlyList<Dictionary<string, object?>>> Batches(List<Dictionary<string, object?>> rows)
    {
        await Task.Yield();
        yield return rows;
    }
}
