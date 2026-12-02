using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Lo que SqlMergeExecutor envía a SQL (columna del DataTable y valor) para las columnas de fecha,
// sin depender de la zona horaria del host: un DateTime en una columna DATETIMEOFFSET hace que
// SqlBulkCopy le ponga el offset local del proceso, y el instante queda desplazado.
public sealed class SqlMergeExecutorDateTimeOffsetTests
{
    [Fact]
    public void A_datetimeoffset_column_is_staged_as_DateTimeOffset_and_a_datetime2_one_as_DateTime()
    {
        Assert.Equal(typeof(DateTimeOffset), SqlMergeExecutor.MapClrType("DATETIMEOFFSET(7)"));
        Assert.Equal(typeof(DateTimeOffset), SqlMergeExecutor.MapClrType("datetimeoffset"));
        Assert.Equal(typeof(DateTime), SqlMergeExecutor.MapClrType("DATETIME2(7)"));
    }

    // Del CSV llega un DateTimeOffset con el offset de origen; del parquet, un DateTime con la hora
    // UTC (Kind Utc o sin Kind). En los tres casos va a SQL el mismo instante con offset cero.
    public static TheoryData<object> SameInstantInputs => new()
    {
        DateTimeOffset.Parse("2026-06-08T12:00:00.1234567+02:00"),
        new DateTime(2026, 6, 8, 10, 0, 0, DateTimeKind.Utc).AddTicks(1_234_567),
        new DateTime(2026, 6, 8, 10, 0, 0, DateTimeKind.Unspecified).AddTicks(1_234_567),
        "2026-06-08T12:00:00.1234567+02:00",
    };

    [Theory]
    [MemberData(nameof(SameInstantInputs))]
    public void A_datetimeoffset_value_is_sent_in_utc_with_a_zero_offset_and_the_same_instant(object input)
    {
        var expected = new DateTimeOffset(2026, 6, 8, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);

        var sent = Assert.IsType<DateTimeOffset>(SqlMergeExecutor.CoerceForSql(input, "DATETIMEOFFSET(7)"));

        Assert.Equal(TimeSpan.Zero, sent.Offset);
        Assert.Equal(expected.UtcTicks, sent.UtcTicks);
    }

    // DATETIME2 no cambia: sigue yendo como DateTime con la hora UTC.
    [Fact]
    public void A_datetime2_value_is_still_sent_as_the_utc_DateTime()
    {
        var sent = Assert.IsType<DateTime>(SqlMergeExecutor.CoerceForSql(DateTimeOffset.Parse("2026-06-08T12:00:00+02:00"), "DATETIME2(7)"));

        Assert.Equal(new DateTime(2026, 6, 8, 10, 0, 0), sent);
        Assert.Null(SqlMergeExecutor.CoerceForSql(null, "DATETIMEOFFSET(7)"));
    }
}
