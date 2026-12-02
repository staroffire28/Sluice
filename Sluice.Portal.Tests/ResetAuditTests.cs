using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// A1: un reset cancelado queda en el registro como Cancelled, y no se corta a medias porque el
// cliente cierre la petición (dejaba SQL truncado, parquets borrados a medias y ninguna entrada).
// El mensaje del reset dice qué tablas se truncaron.
public sealed class ResetAuditTests : IDisposable
{
    private const string PipelineId = "pipe-reset-audit";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-reset-audit-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingAuditLog _audit = new();

    public ResetAuditTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // Cortado antes de tocar nada: queda constancia de que se pidió y se canceló.
    [Fact]
    public async Task A_reset_cancelled_before_it_touches_anything_is_recorded_as_cancelled()
    {
        var parquet = new TokenHonouringArtifacts([$"{PipelineId}/account.parquet"]);
        var stateStore = SeedState("account");
        var service = Service(parquet, stateStore, new RecordingTruncate());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ResetAsync(AuditActor.Ui(), PipelineId, truncateSql: false, acknowledgeHistoryLoss: false, new CancellationToken(canceled: true)));

        Assert.Empty(parquet.Deleted);
        Assert.Equal("2026-06-08T10.00.00Z", stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Cancelled), (entry.Action, entry.Outcome));
    }

    // El cliente corta en el primer borrado: el reset sigue hasta el final (parquets, estado) y deja
    // su entrada Ok, en vez de quedarse a medias y sin registro.
    [Fact]
    public async Task A_reset_cancelled_after_the_first_deletion_finishes_and_is_recorded()
    {
        using var cts = new CancellationTokenSource();
        var parquet = new TokenHonouringArtifacts(
            [$"{PipelineId}/account.parquet", $"{PipelineId}/contact.parquet"],
            onDelete: cts.Cancel);
        var stateStore = SeedState("account", "contact");
        var service = Service(parquet, stateStore, new RecordingTruncate());

        var result = await service.ResetAsync(AuditActor.Ui(), PipelineId, truncateSql: false, acknowledgeHistoryLoss: false, cts.Token);

        Assert.True(result.Completed);
        Assert.Equal(4, parquet.Deleted.Count);
        Assert.Null(stateStore.GetOrCreate(PipelineId).LastProcessedSnapshot);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Ok), (entry.Action, entry.Outcome));
    }

    // Igual si el corte llega a mitad del truncado de SQL: las demás tablas se truncan y se borra el
    // resto, y el mensaje nombra las tablas truncadas.
    [Fact]
    public async Task A_reset_cancelled_while_truncating_finishes_and_names_the_truncated_tables()
    {
        using var cts = new CancellationTokenSource();
        var truncate = new RecordingTruncate(onTruncate: cts.Cancel);
        var parquet = new TokenHonouringArtifacts([$"{PipelineId}/account.parquet", $"{PipelineId}/contact.parquet"]);
        var stateStore = SeedState("account", "contact");
        var service = Service(parquet, stateStore, truncate);

        var result = await service.ResetAsync(AuditActor.Ui(), PipelineId, truncateSql: true, acknowledgeHistoryLoss: false, cts.Token);

        Assert.True(result.Completed);
        Assert.Equal(["account", "contact"], truncate.Truncated);
        Assert.Equal(4, parquet.Deleted.Count);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Ok), (entry.Action, entry.Outcome));
        Assert.Equal(
            $"Pipeline {PipelineId} reseteado con truncado de SQL de account, contact (2 tabla(s) truncada(s), 4 parquet(s) borrado(s)).",
            entry.Message);
    }

    // Un truncado que falla a mitad detiene el reset, pero las tablas anteriores ya quedaron vacías:
    // el mensaje lo dice.
    [Fact]
    public async Task A_reset_stopped_by_a_failed_truncate_names_the_tables_already_truncated()
    {
        var truncate = new RecordingTruncate(failOn: "contact");
        var parquet = new TokenHonouringArtifacts([$"{PipelineId}/account.parquet"]);
        var service = Service(parquet, SeedState("account", "contact"), truncate);

        var result = await service.ResetAsync(AuditActor.Ui(), PipelineId, truncateSql: true, acknowledgeHistoryLoss: false);

        Assert.False(result.Completed);
        Assert.Empty(parquet.Deleted);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.reset", AuditOutcome.Error), (entry.Action, entry.Outcome));
        Assert.Equal($"Reset de {PipelineId} detenido: fallo al truncar contact; se truncaron account.", entry.Message);
    }

    private PipelineStateStore SeedState(params string[] tables)
    {
        var stateStore = new PipelineStateStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        stateStore.Save(new PipelineState
        {
            PipelineId = PipelineId,
            LastProcessedSnapshot = "2026-06-08T10.00.00Z",
            Tables = tables.ToDictionary(t => t, _ => new TableState { RowCount = 10 }, StringComparer.OrdinalIgnoreCase),
        });
        return stateStore;
    }

    private PipelineResetService Service(IParquetArtifactService parquet, PipelineStateStore stateStore, ISqlMergeExecutor merge)
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        return new PipelineResetService(
            options,
            new OnePipeline(),
            stateStore,
            parquet,
            new ConstructOnlySqlConnectionFactory(),
            merge,
            new JobService(new JobStore(options)),
            new TaskStore(options, new SettingsStore(options)),
            _audit,
            new SettingsStore(options));
    }

    // Respeta el token como lo hace ADLS: una llamada con el token cancelado lanza.
    private sealed class TokenHonouringArtifacts(List<string> parquets, Action? onDelete = null) : IParquetArtifactService
    {
        public List<string> Deleted { get; } = [];

        public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pipelineId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<ParquetArtifact>>(parquets.Select(p => new ParquetArtifact(p, 10, null)).ToList());
        }

        public Task<Stream?> OpenAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteAsync(AuditActor actor, string pipelineId, string blobPath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> DeleteUnauditedAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Deleted.Add(blobPath);
            onDelete?.Invoke();
            return Task.FromResult(true);
        }

        public Task<int> DeleteVersionsAsync(string pipelineId, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(0);
        }
    }

    // TRUNCATE falso: apunta lo truncado y respeta el token; falla en la tabla failOn.
    private sealed class RecordingTruncate(string? failOn = null, Action? onTruncate = null) : ISqlMergeExecutor
    {
        public List<string> Truncated { get; } = [];

        public Task<bool> TruncateTableAsync(SqlConnection connection, string schema, string entity, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entity == failOn)
            {
                throw new InvalidOperationException("simulated truncate failure");
            }

            Truncated.Add(entity);
            onTruncate?.Invoke();
            return Task.FromResult(true);
        }

        public Task<int> MergeEntityAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyList<Dictionary<string, object?>> rows, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<long> CountRowsAsync(SqlConnection connection, string schema, string entity, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> DeleteOrphansAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, IReadOnlyCollection<object?> sourceKeys, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CdmEntitySchema> EnsureTableAsync(SqlConnection connection, string schema, string entity, CdmEntitySchema cdmSchema, SqlServerVersion sqlVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ConstructOnlySqlConnectionFactory : ISqlConnectionFactory
    {
        public Task<SqlConnection> OpenAsync(string connectionId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SqlConnection("Server=fake;Database=fake;"));

        public Task<(bool Ok, string Message)> TestAsync(string connectionId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public string GetSchema(string connectionId) => "dbo";
        public SqlServerVersion GetSqlVersion(string connectionId) => SqlServerVersion.SqlServer2022;
    }

    private sealed class OnePipeline : IPipelineService
    {
        public IReadOnlyList<Pipeline> List() => [Get(PipelineId)!];

        public Pipeline? Get(string id) => id == PipelineId
            ? new Pipeline { Id = id, Name = "Test", SourceId = "src-1", DestinationId = "dst-1", Enabled = true }
            : null;

        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pid) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pid) => throw new NotSupportedException();
    }
}
