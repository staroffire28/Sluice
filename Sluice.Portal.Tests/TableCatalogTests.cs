using Sluice.Portal.Tests.Fakes;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Catálogo de tablas (qué hay en el lago y qué se carga) y selección de columnas, sobre un lago
// simulado en carpeta con el LocalFolderClient real.
public sealed class TableCatalogTests : IDisposable
{
    private const string PipelineId = "pipe-cat";
    private const string Closed = "2026-07-01T00.00.00Z";
    private const string Writing = "2026-07-02T00.00.00Z";
    private const string CdmFolder = "Microsoft.Athena.TrickleFeedService";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "sluice-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly TablePauseStore _pauses;
    private readonly ColumnSelectionStore _columns;
    private readonly PipelineStateStore _state;
    private readonly TableCatalogService _catalog;
    private readonly RecordingAuditLog _audit = new();

    public TableCatalogTests()
    {
        _options = Options.Create(new AppOptions { DataDir = Path.Combine(_root, "data") });
        _pauses = new TablePauseStore(_options);
        _columns = new ColumnSelectionStore(_options);
        _state = new PipelineStateStore(_options);
        var lake = new LocalFolderClient(_root, "lake", "parquet");
        _catalog = new TableCatalogService(new SinglePipelineService(PipelineId), new LakeFactory(lake), _state, _pauses, _columns, _audit);

        Write("Changelog/changelog.info", Writing + "\n");
        Write($"{CdmFolder}/ledgertrans-model.json", Model("ledgertrans", "amount"));
        Write($"{Closed}/{CdmFolder}/custtable-model.json", Model("custtable", "creditmax", "memo"));
        Write($"{Closed}/custtable/1.csv", "x");
        Write($"{Closed}/vendtable/1.csv", "x");
        Write($"{Writing}/{CdmFolder}/halfwritten-model.json", Model("halfwritten"));
        Write($"{Closed}/OptionsetMetadata/GlobalOptionsetMetadata.csv", "x");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    // Esquemas de la raíz y del último snapshot cerrado, sus carpetas y lo ya cargado; nada de la
    // carpeta que se está escribiendo ni carpetas de sistema. Una tabla pausada sale excluida.
    [Fact]
    public async Task Tables_come_from_the_lake_and_the_loaded_state()
    {
        _state.Save(new PipelineState { PipelineId = PipelineId, Tables = new() { ["oldtable"] = new TableState { RowCount = 42 } } });
        _pauses.SetPaused(PipelineId, "vendtable", true);

        var tables = await _catalog.ListTablesAsync(PipelineId);

        Assert.Equal(["custtable", "ledgertrans", "oldtable", "vendtable"], tables.Select(t => t.Name));
        Assert.False(tables.Single(t => t.Name == "vendtable").Included);
        Assert.True(tables.Single(t => t.Name == "custtable").Included);
        var loaded = tables.Single(t => t.Name == "oldtable");
        Assert.True(loaded.Loaded);
        Assert.Equal(42, loaded.RowCount);
    }

    [Fact]
    public async Task Excluding_a_table_is_the_same_as_pausing_it()
    {
        _catalog.SetTableIncluded(AuditActor.Ui(), PipelineId, "custtable", included: false);

        Assert.True(_pauses.IsPaused(PipelineId, "custtable"));
        Assert.False((await _catalog.ListTablesAsync(PipelineId)).Single(t => t.Name == "custtable").Included);

        // Tablas y Catálogo pausan por el mismo camino, que deja quién lo hizo.
        _catalog.SetTableIncluded(AuditActor.Ui(), PipelineId, "custtable", included: true);
        Assert.Equal(
            [("table.pause", "custtable"), ("table.resume", "custtable")],
            _audit.Entries.Select(e => (e.Action, e.Target)));
        Assert.All(_audit.Entries, e => Assert.Equal((AuditActor.Ui(), AuditOutcome.Ok, PipelineId), (e.Actor, e.Outcome, e.PipelineId)));
    }

    // Las obligatorias no se pueden excluir; al quitar una exclusión se avisa para re-sincronizar.
    [Fact]
    public async Task Columns_list_the_schema_and_keep_the_required_ones()
    {
        var reincluded = _catalog.SetExcludedColumns(AuditActor.Ui(), PipelineId, "custtable", ["memo", "Id"]);
        Assert.Empty(reincluded);

        var columns = await _catalog.ListColumnsAsync(PipelineId, "custtable");

        Assert.False(columns.Single(c => c.Name == "memo").Included);
        Assert.True(columns.Single(c => c.Name == "creditmax").Included);
        var id = columns.Single(c => c.Name == "Id");
        Assert.True(id.Required);
        Assert.True(id.Included);
        Assert.Equal(1, (await _catalog.ListTablesAsync(PipelineId)).Single(t => t.Name == "custtable").ExcludedColumns);

        Assert.Equal(["memo"], _catalog.SetExcludedColumns(AuditActor.Ui(), PipelineId, "custtable", ["creditmax"]));
        Assert.Equal(
            [("table.columns", "custtable"), ("table.columns", "custtable")],
            _audit.Entries.Select(e => (e.Action, e.Target)));
        Assert.Contains("creditmax", _audit.Entries[1].Message);
    }

    [Fact]
    public void Applying_a_selection_drops_excluded_columns_but_never_the_required_ones()
    {
        var schema = new CdmEntitySchema
        {
            EntityName = "custtable",
            Attributes =
            [
                new CdmAttribute { Name = "Id", SqlType = "UNIQUEIDENTIFIER", IsNullable = false },
                new CdmAttribute { Name = "SinkModifiedOn", SqlType = "DATETIME2(7)" },
                new CdmAttribute { Name = "versionnumber", SqlType = "BIGINT" },
                new CdmAttribute { Name = "IsDelete", SqlType = "BIT" },
                new CdmAttribute { Name = "memo", SqlType = "NVARCHAR(MAX)" },
                new CdmAttribute { Name = "creditmax", SqlType = "DECIMAL(32,6)" },
            ],
        };

        var applied = ColumnSelection.Apply(schema, new HashSet<string>(["MEMO", "id", "IsDelete", "versionnumber"], StringComparer.OrdinalIgnoreCase));

        Assert.Equal(["Id", "SinkModifiedOn", "versionnumber", "IsDelete", "creditmax"], applied.Attributes.Select(a => a.Name));
        Assert.Equal(6, schema.Attributes.Count);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, "lake", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string Model(string entity, params string[] columns) => JsonSerializer.Serialize(new
    {
        definitions = new[]
        {
            new
            {
                entityName = entity,
                hasAttributes = new[] { new { name = "Id", dataType = "guid" }, new { name = "SinkModifiedOn", dataType = "dateTime" } }
                    .Concat(columns.Select(c => new { name = c, dataType = "string" }))
                    .ToArray(),
            },
        },
    });

    private sealed class LakeFactory(LocalFolderClient lake) : IAdlsClientFactory
    {
        public Task<IAdlsClient> CreateAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IAdlsClient>(lake);

        public Task<IParquetStore> CreateParquetStoreAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IParquetStore>(lake);

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class SinglePipelineService(string id) : IPipelineService
    {
        public IReadOnlyList<PipelineModel> List() => throw new NotSupportedException();

        public PipelineModel? Get(string pipelineId) => pipelineId == id
            ? new PipelineModel { Id = id, Name = id, SourceId = "src-1", DestinationId = "dst-1" }
            : null;

        public PipelineModel Create(AuditActor actor, PipelineModel pipeline) => throw new NotSupportedException();
        public Task<PipelineModel?> UpdateAsync(AuditActor actor, string pipelineId, PipelineModel pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineModel? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string pipelineId, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }
}
