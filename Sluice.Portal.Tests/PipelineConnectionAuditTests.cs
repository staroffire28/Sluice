using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Auditoría de pipelines y conexiones: cada acción deja UNA entrada con quién actuó y su resultado,
// y borrar un pipeline deja constancia de lo que se descartó de su cola. El reset y el borrado de
// parquet se comprueban en PipelineResetServiceTests y ParquetArtifactServiceTests.
public sealed class PipelineConnectionAuditTests : IDisposable
{
    private static readonly AuditActor User = new(AuditActor.UserSource, "api", "10.0.0.5 · s:ab12cd34");

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pipe-conn-audit-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingAuditLog _audit = new();
    private readonly PipelineRunQueue _queue;
    private readonly PipelineService _pipelines;
    private readonly ConnectionService _connections;

    public PipelineConnectionAuditTests()
    {
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        var connectionStore = new ConnectionStore(options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        var pipelineStore = new PipelineStore(options);
        _queue = new PipelineRunQueue(options);
        _pipelines = TestPipelines.Create(options, pipelineStore, connectionStore, _queue, audit: _audit);
        _connections = new ConnectionService(connectionStore, pipelineStore, null!, null!, _audit, new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options)), options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Creating_updating_and_deleting_a_connection_records_one_entry_each()
    {
        _connections.Create(User, Source("conn-src-a"));
        await _connections.UpdateAsync(User, "conn-src-a", Source("conn-src-a") with { Name = "Origen A2" });
        Assert.Null(_connections.Delete(User, "conn-src-a"));

        Assert.Equal(
            [("connection.create", AuditOutcome.Ok), ("connection.update", AuditOutcome.Ok), ("connection.delete", AuditOutcome.Ok)],
            _audit.Entries.Select(e => (e.Action, e.Outcome)));
        Assert.All(_audit.Entries, e => Assert.Equal(("conn-src-a", User), (e.Target, e.Actor)));
        Assert.Contains("Origen A2", _audit.Entries[1].Message);
    }

    [Fact]
    public void Deleting_a_connection_in_use_is_recorded_as_rejected()
    {
        CreatePipeline("pipe-a");

        var error = _connections.Delete(User, "conn-src");

        Assert.Contains("in use", error);
        var entry = _audit.Entries.Last();
        Assert.Equal(("connection.delete", AuditOutcome.Rejected, "conn-src"), (entry.Action, entry.Outcome, entry.Target));
    }

    // Una prueba que no conecta no lanza: queda como Error con su mensaje.
    [Fact]
    public async Task A_connection_test_that_fails_is_recorded_as_error()
    {
        var result = await _connections.TestAsync(User, "conn-que-no-existe");

        Assert.False(result.Ok);
        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("connection.test", AuditOutcome.Error, "conn-que-no-existe"), (entry.Action, entry.Outcome, entry.Target));
        Assert.Contains("Connection not found.", entry.Message);
    }

    [Fact]
    public async Task Creating_updating_and_toggling_a_pipeline_records_one_entry_each()
    {
        CreatePipeline("pipe-a");
        await _pipelines.UpdateAsync(User, "pipe-a", _pipelines.Get("pipe-a")! with { Name = "Pipeline A2" });
        _pipelines.SetScheduler(User, "pipe-a", enabled: true);

        var pipelineEntries = _audit.Entries.Where(e => e.Action.StartsWith("pipeline.", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            [("pipeline.create", AuditOutcome.Ok), ("pipeline.update", AuditOutcome.Ok), ("pipeline.scheduler", AuditOutcome.Ok)],
            pipelineEntries.Select(e => (e.Action, e.Outcome)));
        Assert.All(pipelineEntries, e => Assert.Equal("pipe-a", e.PipelineId));
        Assert.Contains("activado", pipelineEntries[2].Message);
        Assert.True(_pipelines.Get("pipe-a")!.Enabled);
    }

    [Fact]
    public void Creating_a_pipeline_with_a_reserved_id_is_recorded_as_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => _pipelines.Create(User, Pipeline("_versions")));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.create", AuditOutcome.Rejected, "_versions"), (entry.Action, entry.Outcome, entry.PipelineId));
    }

    [Fact]
    public async Task Updating_or_toggling_a_missing_pipeline_is_recorded_as_rejected()
    {
        Assert.Null(await _pipelines.UpdateAsync(User, "no-existe", Pipeline("no-existe")));
        Assert.Null(_pipelines.SetScheduler(User, "no-existe", enabled: true));

        Assert.Equal([AuditOutcome.Rejected, AuditOutcome.Rejected], _audit.Entries.Select(e => e.Outcome));
    }

    // Borrar el pipeline descarta lo que tenía en cola, y lo deja escrito.
    [Fact]
    public async Task Deleting_a_pipeline_records_the_delete_and_the_discarded_queued_run()
    {
        CreatePipeline("pipe-a");
        _queue.TryEnqueue("pipe-a", new QueuedRun(JobType.Force, DateTimeOffset.UtcNow));

        Assert.Null(await _pipelines.DeleteAsync(User, "pipe-a", wipeState: true));

        var pipelineEntries = _audit.Entries.Where(e => e.PipelineId == "pipe-a").Skip(1).ToList();
        Assert.Equal(
            [("pipeline.queue.discarded", AuditOutcome.Ok), ("pipeline.delete", AuditOutcome.Ok)],
            pipelineEntries.Select(e => (e.Action, e.Outcome)));
        Assert.Contains("Force", pipelineEntries[0].Message);
        Assert.Contains("con borrado de estado", pipelineEntries[1].Message);
        Assert.Null(_queue.Get("pipe-a"));
    }

    [Fact]
    public async Task Deleting_a_missing_pipeline_is_recorded_as_rejected()
    {
        Assert.NotNull(await _pipelines.DeleteAsync(User, "no-existe", wipeState: false));

        var entry = Assert.Single(_audit.Entries);
        Assert.Equal(("pipeline.delete", AuditOutcome.Rejected), (entry.Action, entry.Outcome));
    }

    private void CreatePipeline(string id)
    {
        if (_connections.Get("conn-src") is null)
        {
            _connections.Create(User, Source("conn-src"));
            _connections.Create(User, new Connection { Id = "conn-dst", Name = "Destino", Role = ConnectionRole.Destination, Type = "sqlserver" });
        }

        _pipelines.Create(User, Pipeline(id));
    }

    private static PipelineModel Pipeline(string id) =>
        new() { Id = id, Name = id, SourceId = "conn-src", DestinationId = "conn-dst" };

    private static Connection Source(string id) =>
        new() { Id = id, Name = "Origen", Role = ConnectionRole.Source, Type = "local" };
}
