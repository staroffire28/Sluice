using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Comparación de las columnas de la tabla SQL (INFORMATION_SCHEMA.COLUMNS) con el esquema del origen
// que carga la etapa SQL. Los tipos de SQL llegan como los devuelve INFORMATION_SCHEMA en SQL Server
// 2022 (ver SqlStageMergeIntegrationTests, que lo mide contra el SQL real).
public class ColumnDriftTests
{
    private static readonly IReadOnlySet<string> NoExcluded = new HashSet<string>();

    private static CdmEntitySchema Source(params (string Name, string Type)[] columns) => new()
    {
        EntityName = "custtable",
        Attributes = [.. columns.Select(c => new CdmAttribute { Name = c.Name, SqlType = c.Type })],
    };

    private static SqlColumnType Col(string name, string dataType, int? length = null, int? precision = null, int? scale = null, int? dateTimePrecision = null) =>
        new(name, dataType, length, precision, scale, dateTimePrecision);

    [Theory]
    [InlineData("decimal", null, 38, 6, null, "DECIMAL(38,6)")]
    [InlineData("numeric", null, 10, 2, null, "NUMERIC(10,2)")]
    [InlineData("nvarchar", -1, null, null, null, "NVARCHAR(MAX)")]
    [InlineData("nvarchar", 50, null, null, null, "NVARCHAR(50)")]
    [InlineData("varchar", 20, null, null, null, "VARCHAR(20)")]
    [InlineData("datetime2", null, null, null, 7, "DATETIME2(7)")]
    [InlineData("datetime2", null, null, null, 3, "DATETIME2(3)")]
    [InlineData("datetimeoffset", null, null, null, 7, "DATETIMEOFFSET(7)")]
    [InlineData("int", null, 10, 0, null, "INT")]
    [InlineData("bigint", null, 19, 0, null, "BIGINT")]
    [InlineData("float", null, 53, null, null, "FLOAT")]
    [InlineData("real", null, 24, null, null, "REAL")]
    [InlineData("datetime", null, null, null, 3, "DATETIME")]
    [InlineData("uniqueidentifier", null, null, null, null, "UNIQUEIDENTIFIER")]
    public void Describes_the_sql_type_like_the_mapper_writes_it(string dataType, int? length, int? precision, int? scale, int? dateTimePrecision, string expected)
    {
        Assert.Equal(expected, ColumnDrift.Describe(Col("c", dataType, length, precision, scale, dateTimePrecision)));
    }

    // Lo que deja la etapa SQL con cada tipo de SqlTypeMapper (más NVARCHAR(n) de tablas antiguas y
    // los DATETIME2/DATETIMEOFFSET sin precisión que admite SqlMergeBuilder): ninguna diferencia.
    [Fact]
    public void Every_mapped_type_matches_what_information_schema_returns_for_it()
    {
        var source = Source(
            ("Id", "UNIQUEIDENTIFIER"), ("SinkModifiedOn", "DATETIME2(7)"), ("Flag", "BIT"),
            ("Amount", "DECIMAL(38,6)"), ("Score", "FLOAT"), ("Qty", "INT"), ("Big", "BIGINT"), ("Small", "SMALLINT"),
            ("StampTz", "DATETIMEOFFSET(7)"), ("Code", "NVARCHAR(MAX)"), ("Legacy", "NVARCHAR(50)"),
            ("Plain2", "DATETIME2"), ("PlainTz", "datetimeoffset"));
        var table = new[]
        {
            Col("id", "uniqueidentifier"), Col("SinkModifiedOn", "datetime2", dateTimePrecision: 7), Col("Flag", "bit"),
            Col("Amount", "decimal", precision: 38, scale: 6), Col("Score", "float", precision: 53), Col("Qty", "int", precision: 10, scale: 0),
            Col("Big", "bigint", precision: 19, scale: 0), Col("Small", "smallint", precision: 5, scale: 0),
            Col("StampTz", "datetimeoffset", dateTimePrecision: 7), Col("Code", "nvarchar", length: -1),
            // La etapa amplía a MAX el texto de longitud fija, en un sentido o en el otro.
            Col("Legacy", "nvarchar", length: -1), Col("Plain2", "datetime2", dateTimePrecision: 7), Col("PlainTz", "datetimeoffset", dateTimePrecision: 7),
        };

        var (mismatches, notInSource) = ColumnDrift.Compare(table, source, NoExcluded);

        Assert.Null(mismatches);
        Assert.Null(notInSource);
    }

    [Fact]
    public void Any_text_length_matches_any_other()
    {
        var (mismatches, _) = ColumnDrift.Compare([Col("Name", "nvarchar", length: 20)], Source(("Name", "NVARCHAR(MAX)")), NoExcluded);

        Assert.Null(mismatches);
    }

    [Fact]
    public void A_different_type_name_precision_or_scale_is_a_mismatch_even_when_the_table_is_wider()
    {
        var table = new[]
        {
            Col("Qty", "int", precision: 10, scale: 0),
            Col("Amount", "decimal", precision: 38, scale: 6),
            Col("Ratio", "decimal", precision: 32, scale: 16),
            Col("Stamp", "datetime2", dateTimePrecision: 3),
            Col("Code", "varchar", length: 20),
            Col("Small", "bigint", precision: 19, scale: 0),
        };
        var source = Source(
            ("Qty", "DECIMAL(38,6)"), ("Amount", "DECIMAL(38,4)"), ("Ratio", "DECIMAL(38,16)"),
            ("Stamp", "DATETIME2(7)"), ("Code", "NVARCHAR(MAX)"), ("Small", "SMALLINT"));

        var (mismatches, notInSource) = ColumnDrift.Compare(table, source, NoExcluded);

        Assert.Equal(
            [
                new ColumnTypeMismatch("Qty", "INT", "DECIMAL(38,6)"),
                new ColumnTypeMismatch("Amount", "DECIMAL(38,6)", "DECIMAL(38,4)"),
                new ColumnTypeMismatch("Ratio", "DECIMAL(32,16)", "DECIMAL(38,16)"),
                new ColumnTypeMismatch("Stamp", "DATETIME2(3)", "DATETIME2(7)"),
                new ColumnTypeMismatch("Code", "VARCHAR(20)", "NVARCHAR(MAX)"),
                // BIGINT es más ancho que SMALLINT: cuenta igual (límite conocido).
                new ColumnTypeMismatch("Small", "BIGINT", "SMALLINT"),
            ],
            mismatches);
        Assert.Null(notInSource);
    }

    // NUMERIC y DECIMAL son el mismo tipo en SQL Server: solo cuentan precisión y escala.
    [Fact]
    public void Numeric_and_decimal_with_the_same_precision_and_scale_match()
    {
        var (mismatches, _) = ColumnDrift.Compare(
            [Col("A", "numeric", precision: 38, scale: 6), Col("B", "numeric", precision: 18, scale: 2)],
            Source(("A", "DECIMAL(38,6)"), ("B", "DECIMAL(38,6)")), NoExcluded);

        Assert.Equal([new ColumnTypeMismatch("B", "NUMERIC(18,2)", "DECIMAL(38,6)")], mismatches);
    }

    [Fact]
    public void A_table_column_the_source_does_not_send_is_listed_unless_it_is_excluded_in_the_catalog()
    {
        var table = new[]
        {
            Col("Id", "uniqueidentifier"), Col("Vanished", "nvarchar", length: -1),
            Col("excludedcol", "int", precision: 10, scale: 0), Col("Manual", "bit"),
        };
        var excluded = new HashSet<string>(["ExcludedCol"]);

        var (mismatches, notInSource) = ColumnDrift.Compare(table, Source(("ID", "UNIQUEIDENTIFIER")), excluded);

        Assert.Null(mismatches);
        Assert.Equal(["Vanished", "Manual"], notInSource);
    }

    [Fact]
    public void A_table_that_does_not_exist_has_no_drift()
    {
        var (mismatches, notInSource) = ColumnDrift.Compare([], Source(("Id", "UNIQUEIDENTIFIER")), NoExcluded);

        Assert.Null(mismatches);
        Assert.Null(notInSource);
    }
}
