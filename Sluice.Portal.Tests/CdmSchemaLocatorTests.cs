using Sluice.Portal.Services.Adls;

namespace Sluice.Portal.Tests;

// Búsqueda del {entity}-model.json: el ingest la hace por cada entidad y snapshot, y antes listaba todas
// las carpetas de snapshots del lago en cada llamada aunque el esquema estuviera en el primer candidato.
public sealed class CdmSchemaLocatorTests
{
    private const string Cdm = "Microsoft.Athena.TrickleFeedService";

    private const string Model = """
        { "entities": [{ "name": "account", "attributes": [{ "name": "name", "dataType": "string" }] }] }
        """;

    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _reads = [];
    private int _listCalls;

    private Task<Sluice.Portal.Models.CdmEntitySchema> FindAsync(string snapshot, string? settled) =>
        CdmSchemaLocator.FindAsync("account", snapshot, settled,
            candidate =>
            {
                _reads.Add(candidate);
                return Task.FromResult(_files.GetValueOrDefault(candidate));
            },
            () =>
            {
                _listCalls++;
                return Task.FromResult<IReadOnlyList<string>>(["2026-06-01T00.00.00Z", "2026-06-02T00.00.00Z", "2026-06-03T00.00.00Z"]);
            });

    [Fact]
    public async Task Schema_in_the_snapshot_does_not_list_the_folders()
    {
        _files[$"2026-06-02T00.00.00Z/{Cdm}/account-model.json"] = Model;

        var schema = await FindAsync("2026-06-02T00.00.00Z", "2026-06-03T00.00.00Z");

        Assert.Equal("account", schema.EntityName);
        Assert.Equal(0, _listCalls);
        Assert.Single(_reads);
    }

    [Fact]
    public async Task Schema_in_the_settled_snapshot_does_not_list_the_folders()
    {
        _files[$"2026-06-03T00.00.00Z/{Cdm}/account-model.json"] = Model;

        await FindAsync("2026-06-02T00.00.00Z", "2026-06-03T00.00.00Z");

        Assert.Equal(0, _listCalls);
        Assert.Equal(2, _reads.Count);
    }

    // Fallback: ni el snapshot ni el sellado lo tienen. Se listan las carpetas una vez y se encuentra en
    // otra, sin volver a leer los dos candidatos ya probados.
    [Fact]
    public async Task Schema_elsewhere_lists_the_folders_once_and_is_found()
    {
        _files[$"2026-06-01T00.00.00Z/{Cdm}/account-model.json"] = Model;

        var schema = await FindAsync("2026-06-02T00.00.00Z", "2026-06-03T00.00.00Z");

        Assert.Equal("account", schema.EntityName);
        Assert.Equal(1, _listCalls);
        Assert.Equal(_reads.Count, _reads.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public async Task Schema_only_at_the_root_is_found_last()
    {
        _files[$"{Cdm}/account-model.json"] = Model;

        var schema = await FindAsync("2026-06-02T00.00.00Z", null);

        Assert.Equal("account", schema.EntityName);
        Assert.Equal($"{Cdm}/account-model.json", _reads[^1]);
    }

    [Fact]
    public async Task Schema_nowhere_throws()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => FindAsync("2026-06-02T00.00.00Z", null));

        Assert.Contains("CDM schema not found", error.Message);
    }
}
