using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

public sealed class JobEntityResultMergerTests
{
    [Fact]
    public void Merge_DuplicateExistingEntities_LastWinsWithoutThrowing()
    {
        var existing = new List<JobEntityResult>
        {
            new() { Entity = "accountingdistributiontemplate", CsvRows = 0, Status = "ok", Message = "Snapshot 1" },
            new() { Entity = "accountingdistributiontemplate", CsvRows = 0, Status = "ok", Message = "Snapshot 2" },
        };

        var updates = new List<JobEntityResult>
        {
            new()
            {
                Entity = "accountingdistributiontemplate",
                CsvRows = 120,
                SqlRows = 80,
                Status = "ok",
                Message = "Merged 40 row(s).",
            },
        };

        var merged = JobEntityResultMerger.Merge(existing, updates);

        Assert.Single(merged);
        Assert.Equal(80, merged[0].SqlRows);
        Assert.Equal("Merged 40 row(s).", merged[0].Message);
    }

    // La etapa SQL reescribe el mensaje de la tabla ("Merged N row(s)."): el aviso del ingest
    // (valores ilegibles, fallo parcial) se conserva detrás en vez de perderse.
    [Fact]
    public void Merge_keeps_the_ingest_warning_after_the_sql_message()
    {
        var existing = new List<JobEntityResult>
        {
            new() { Entity = "custtable", Status = "ok", Message = "3 row(s) from snapshot S1 — ADVERTENCIA: 1 valor(es) ilegible(s) cargado(s) como NULL (Amount: 1 (p. ej. 'doce'))." },
        };
        var updates = new List<JobEntityResult>
        {
            new() { Entity = "custtable", Status = "ok", SqlRows = 3, Message = "Merged 3 row(s)." },
        };

        var merged = Assert.Single(JobEntityResultMerger.Merge(existing, updates));

        Assert.Equal("Merged 3 row(s). — ADVERTENCIA: 1 valor(es) ilegible(s) cargado(s) como NULL (Amount: 1 (p. ej. 'doce')).", merged.Message);
    }

    [Fact]
    public void Merge_PreservesUnrelatedEntities()
    {
        var existing = new List<JobEntityResult>
        {
            new() { Entity = "bankgroup", CsvRows = 10, Status = "ok" },
            new() { Entity = "bankgroup", CsvRows = 5, Status = "ok" },
        };

        var updates = new List<JobEntityResult>
        {
            new() { Entity = "securityrole", CsvRows = 3, SqlRows = 3, Status = "ok" },
        };

        var merged = JobEntityResultMerger.Merge(existing, updates);

        Assert.Equal(2, merged.Count);
        Assert.Contains(merged, e => e.Entity == "bankgroup" && e.CsvRows == 5);
        Assert.Contains(merged, e => e.Entity == "securityrole" && e.SqlRows == 3);
    }
}