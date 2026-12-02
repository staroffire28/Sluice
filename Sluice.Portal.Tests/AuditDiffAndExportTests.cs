using System.Net;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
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

// A1 (bajos): editar una conexión o un pipeline deja en el registro qué claves cambiaron (los
// secretos solo como "cambiado", nunca su valor); las descargas de parquet y la exportación del
// registro también quedan registradas, y el CSV del registro lleva el resultado y el objetivo.
public sealed class AuditDiffAndExportTests : IClassFixture<ApiWebApplicationFactory>, IDisposable
{
    private static readonly AuditActor User = new(AuditActor.UserSource, "api", "10.0.0.5 · s:ab12cd34");

    private readonly ApiWebApplicationFactory _factory;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-audit-diff-" + Guid.NewGuid().ToString("N"));
    private readonly ActivityLogStore _log;
    private readonly ConnectionService _connections;
    private readonly PipelineService _pipelines;

    public AuditDiffAndExportTests(ApiWebApplicationFactory factory)
    {
        _factory = factory;
        Directory.CreateDirectory(_dataDir);
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        _log = new ActivityLogStore(options);
        var connectionStore = new ConnectionStore(options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()));
        var pipelineStore = new PipelineStore(options);
        _pipelines = TestPipelines.Create(options, pipelineStore, connectionStore, new PipelineRunQueue(options), audit: _log);
        _connections = new ConnectionService(connectionStore, pipelineStore, null!, null!, _log,
            new JobService(new JobStore(options)), new TaskStore(options, new SettingsStore(options)), options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Editing_a_connection_records_the_changed_keys_and_secrets_only_as_changed()
    {
        _connections.Create(User, Destination(host: "sql1", password: "secreto-viejo"));

        await _connections.UpdateAsync(User, "conn-dst", Destination(host: "sql2", password: "secreto-nuevo"));

        var entry = _log.Query(new ActivityLogFilter()).First(e => e.Action == "connection.update");
        Assert.Contains("host: sql1 → sql2", entry.Message);
        Assert.Contains("secretos cambiados: password", entry.Message);
        Assert.DoesNotContain("database", entry.Message);
        var logText = string.Join("\n", Directory.GetFiles(Path.Combine(_dataDir, "logs")).Select(File.ReadAllText));
        Assert.DoesNotContain("secreto-viejo", logText);
        Assert.DoesNotContain("secreto-nuevo", logText);
    }

    [Fact]
    public async Task Editing_a_pipeline_records_the_changed_fields()
    {
        _connections.Create(User, new Connection { Id = "conn-src", Name = "Origen", Role = ConnectionRole.Source, Type = "local" });
        _connections.Create(User, Destination(host: "sql1", password: "x"));
        _pipelines.Create(User, new PipelineModel { Id = "pipe-a", Name = "pipe-a", SourceId = "conn-src", DestinationId = "conn-dst" });
        var edited = new PipelineModel { Id = "pipe-a", Name = "Pipe A", SourceId = "conn-src", DestinationId = "conn-dst", DeleteMode = DeleteMode.Ignore };

        await _pipelines.UpdateAsync(User, "pipe-a", edited);
        await _pipelines.UpdateAsync(User, "pipe-a", edited);

        var updates = _log.Query(new ActivityLogFilter()).Where(e => e.Action == "pipeline.update").Reverse().ToList();
        Assert.Contains("name: pipe-a → Pipe A", updates[0].Message);
        Assert.Contains("deleteMode: delete → ignore", updates[0].Message);
        Assert.DoesNotContain("createdAt", updates[0].Message);
        // Guardar sin cambios deja la entrada de siempre.
        Assert.Equal("Pipeline Pipe A actualizado.", updates[1].Message);
    }

    [Fact]
    public async Task Downloading_parquet_and_exporting_the_log_are_audited_and_the_csv_has_outcome_and_target()
    {
        var client = _factory.CreateAuthenticatedClient();
        var log = _factory.Services.GetRequiredService<IActivityLog>();

        var download = await client.GetAsync("/api/pipelines/pipe-no-existe/parquet/download?path=otro-pipeline/account.parquet");
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
        var export = await client.GetAsync("/api/logs/export?search=parquet.download");
        var csv = (await export.Content.ReadAsStringAsync()).TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var entries = log.Query(new ActivityLogFilter());
        var downloaded = entries.First(e => e.Action == "parquet.download");
        Assert.Equal((AuditOutcome.Rejected, "otro-pipeline/account.parquet"), (downloaded.Outcome, downloaded.Target));
        Assert.Contains(entries, e => e.Action == "logs.export" && e.Outcome == AuditOutcome.Ok);
        Assert.Contains("Outcome", csv[0]);
        Assert.Contains("Target", csv[0]);
        Assert.Contains(csv.Skip(1), line => line.Contains("parquet.download") && line.Contains("rejected") && line.Contains("otro-pipeline/account.parquet"));
    }

    private static Connection Destination(string host, string password) => new()
    {
        Id = "conn-dst",
        Name = "Destino",
        Role = ConnectionRole.Destination,
        Type = "sqlserver",
        Config = new() { ["host"] = host, ["database"] = "dw", ["user"] = "sa", ["password"] = password },
    };
}
