using Sluice.Portal.Models;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

public class SchemaDiffTests
{
    private static CdmEntitySchema Schema(params (string Name, string Type)[] columns) => new()
    {
        EntityName = "custtable",
        Attributes = [.. columns.Select(c => new CdmAttribute { Name = c.Name, SqlType = c.Type })],
    };

    [Fact]
    public void Detects_added_removed_and_retyped_columns_ignoring_case()
    {
        var previous = Schema(("Id", "UNIQUEIDENTIFIER"), ("creditmax", "DECIMAL(38,6)"), ("legacy", "NVARCHAR(MAX)"));
        var current = Schema(("Id", "UNIQUEIDENTIFIER"), ("CreditMax", "NVARCHAR(MAX)"), ("blocked", "BIGINT"));

        var diff = SchemaDiff.Compare(previous, current);

        Assert.Equal(["blocked"], diff.Added);
        Assert.Equal(["legacy"], diff.Removed);
        Assert.Equal([("CreditMax", "DECIMAL(38,6)", "NVARCHAR(MAX)")], diff.TypeChanged);
        Assert.False(diff.IsEmpty);
    }

    [Fact]
    public void The_same_schema_has_no_changes()
    {
        var schema = Schema(("Id", "UNIQUEIDENTIFIER"), ("name", "NVARCHAR(MAX)"));

        Assert.True(SchemaDiff.Compare(schema, schema).IsEmpty);
    }
}
