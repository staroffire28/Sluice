using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Auth;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// Auditoría: Record guarda quién actuó (canal y cliente), el outcome y el objetivo, y la máquina
// pasa de Actor a Host sin dejar de leer las entradas antiguas.
public sealed class AuditLogTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-audit-" + Guid.NewGuid().ToString("N"));
    private readonly ActivityLogStore _log;

    public AuditLogTests() =>
        _log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Record_writes_actor_outcome_target_and_host()
    {
        var actor = new AuditActor(AuditActor.UserSource, "api", "10.0.0.5 · s:ab12cd34");

        _log.Record(actor, "parquet.delete", AuditOutcome.Ok, "pipe-1", "job-1", "parquet/account.parquet", "Parquet borrado.");

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal("user", entry.Source);
        Assert.Equal("api", entry.Channel);
        Assert.Equal("10.0.0.5 · s:ab12cd34", entry.Client);
        Assert.Equal(AuditOutcome.Ok, entry.Outcome);
        Assert.Equal("parquet/account.parquet", entry.Target);
        Assert.Equal("pipe-1", entry.PipelineId);
        Assert.Equal("job-1", entry.JobId);
        Assert.Equal(Environment.MachineName, entry.Host);
        Assert.Null(entry.Actor);
        Assert.Equal("api · 10.0.0.5 · s:ab12cd34", entry.ActorLabel);

        // El JSONL guarda el outcome como texto y no guarda las propiedades calculadas.
        var line = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_dataDir, "logs"))));
        Assert.Matches("\"outcome\":\\s*\"ok\"", line);
        Assert.DoesNotContain("actorLabel", line);
        Assert.DoesNotContain("hostName", line);
    }

    [Theory]
    [InlineData(AuditOutcome.Ok, "info")]
    [InlineData(AuditOutcome.Rejected, "warning")]
    [InlineData(AuditOutcome.Error, "error")]
    public void Record_level_follows_outcome(AuditOutcome outcome, string level)
    {
        _log.Record(AuditActor.Scheduler, "pipeline.run", outcome, "pipe-1", null, null, "corrida");

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal(level, entry.Level);
        Assert.Equal("system", entry.Source);
        Assert.Equal("scheduler", entry.ActorLabel);
        Assert.Null(entry.Client);
    }

    [Fact]
    public void LogSystem_writes_the_machine_as_host()
    {
        _log.LogSystem("retention.sweep", "barrido");

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal(Environment.MachineName, entry.Host);
        Assert.Null(entry.Actor);
        Assert.Null(entry.Channel);
        Assert.Equal(Environment.MachineName, entry.ActorLabel);
    }

    // Las líneas escritas antes de la auditoría guardaban la máquina en "actor".
    [Fact]
    public void Old_entries_with_actor_read_as_host()
    {
        var dir = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(dir);
        File.WriteAllText(
            Path.Combine(dir, "activity-OLDHOST.jsonl"),
            """{"timestamp":"2026-10-01T10:00:00+00:00","source":"user","level":"info","action":"pipeline.run","message":"antigua","actor":"OLDHOST"}""" + "\n");

        var entry = Assert.Single(_log.Query(new ActivityLogFilter()));
        Assert.Equal("antigua", entry.Message);
        Assert.Equal("OLDHOST", entry.HostName);
        Assert.Equal("OLDHOST", entry.ActorLabel);
        Assert.Null(entry.Outcome);
    }

    [Theory]
    [InlineData("10.9.8.7")]
    [InlineData("s:ab12")]
    [InlineData("canal-de-prueba")]
    [InlineData("account.parquet")]
    public void Search_matches_who_and_target(string search)
    {
        _log.Record(new AuditActor(AuditActor.UserSource, "canal-de-prueba", "10.9.8.7 · s:ab12cd34"), "parquet.delete", AuditOutcome.Ok, "pipe-1", null, "account.parquet", "borrado");
        _log.LogSystem("retention.sweep", "otra cosa");

        var entry = Assert.Single(_log.Query(new ActivityLogFilter(Search: search)));
        Assert.Equal("borrado", entry.Message);
    }

    [Fact]
    public void FromHttp_uses_api_channel_ip_and_a_short_session_hash()
    {
        const string token = "token-secreto-de-la-sesion";
        var context = Context("10.0.0.5", token);

        var actor = AuditActor.FromHttp(context);

        Assert.Equal("user", actor.Source);
        Assert.Equal("api", actor.Channel);
        Assert.Matches(@"^10\.0\.0\.5 · s:[0-9a-f]{8}$", actor.Client);
        Assert.DoesNotContain(token, actor.Client);
        Assert.Equal(actor.Client, AuditActor.FromHttp(Context("10.0.0.5", token)).Client);
        Assert.NotEqual(actor.Client, AuditActor.FromHttp(Context("10.0.0.5", "otro-token")).Client);
    }

    // AUTH_MODE=none: no hay cookie de sesión, solo la IP.
    [Fact]
    public void FromHttp_without_session_cookie_keeps_only_the_ip()
    {
        Assert.Equal("10.0.0.5", AuditActor.FromHttp(Context("10.0.0.5", null)).Client);
        Assert.Null(AuditActor.FromHttp(Context(null, null)).Client);
    }

    [Fact]
    public void CircuitAuditActor_is_ui_with_the_client_from_the_static_render()
    {
        var circuit = new CircuitAuditActor();
        Assert.Equal(AuditActor.Ui(), circuit.Current);

        circuit.Set("10.0.0.5 · s:ab12cd34");

        Assert.Equal(new AuditActor("user", "ui", "10.0.0.5 · s:ab12cd34"), circuit.Current);
    }

    private static DefaultHttpContext Context(string? ip, string? sessionToken)
    {
        var context = new DefaultHttpContext();
        if (ip is not null)
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        }

        if (sessionToken is not null)
        {
            context.Request.Headers.Cookie = $"{AuthConstants.SessionCookieName}={sessionToken}";
        }

        return context;
    }
}
