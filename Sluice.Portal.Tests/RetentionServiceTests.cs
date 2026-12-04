using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Cubre el janitor de retención: el job es la unidad de purga y sus artefactos (runs,
// reportes, tareas done, staging) lo siguen. Usa un DataDir temporal y un "ahora"
// inyectado, sin reloj real ni FS de producción.
public sealed class RetentionServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private const int K = RetentionService.KeepLastPerPipeline; // 50

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "retention-" + Guid.NewGuid().ToString("N"));
    private readonly JobStore _jobs;
    private readonly ReportStore _reports;
    private readonly ActivityLogStore _activity;
    private readonly RetentionService _service;

    public RetentionServiceTests()
    {
        DataDirectoryInitializer.EnsureLayout(_dir);
        var opts = Options.Create(new AppOptions { DataDir = _dir });
        _jobs = new JobStore(opts);
        _reports = new ReportStore(opts);
        _activity = new ActivityLogStore(opts);
        _service = new RetentionService(opts, _activity, NullLogger<RetentionService>.Instance);
    }

    private static AppSettings Settings(int days = 90) => new() { RetentionDays = days };

    private void WriteJob(string id, string pipelineId, DateTimeOffset when, JobStatus status = JobStatus.Ok) =>
        _jobs.Save(new Job
        {
            Id = id,
            PipelineId = pipelineId,
            Status = status,
            StartedAt = when,
            FinishedAt = status == JobStatus.Running ? null : when,
        });

    private string WriteRun(string pipelineId, string jobId)
    {
        var dir = Path.Combine(_dir, pipelineId, "runs", jobId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "ingest_manifest.json"), "{}");
        return dir;
    }

    private string WriteStaging(string jobId)
    {
        var dir = Path.Combine(_dir, "staging", jobId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "00000.parquet"), "x");
        return dir;
    }

    private void WriteDoneTask(string jobId, string pipelineId, PipelineStage stage = PipelineStage.Ingest) =>
        WriteTerminalTask(jobId, pipelineId, stage, "done", PipelineTaskStatus.Done);

    private void WriteErrorTask(string jobId, string pipelineId, PipelineStage stage = PipelineStage.Ingest) =>
        WriteTerminalTask(jobId, pipelineId, stage, "error", PipelineTaskStatus.Error);

    private void WriteTerminalTask(string jobId, string pipelineId, PipelineStage stage, string terminal, PipelineTaskStatus status)
    {
        var task = new PipelineTask
        {
            Id = Guid.NewGuid().ToString("N"),
            Stage = stage,
            PipelineId = pipelineId,
            JobId = jobId,
            Status = status,
            FinishedAt = Now,
        };
        var dir = Path.Combine(_dir, "tasks", stage.ToString().ToLowerInvariant(), terminal);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"{task.Id}.json"), JsonSerializer.Serialize(task, JsonDefaults.Options));
    }

    private int JobFileCount() => Directory.GetFiles(Path.Combine(_dir, "jobs"), "*.json").Length;

    private static string DoneTaskFile(string dir) => Directory.GetFiles(dir, "*.json").Single();

    // Un artefacto sin job solo se purga pasado el periodo de gracia (podría ser de un job
    // que se está creando): los "huérfanos viejos" de los tests se fechan antes de Now.
    private static void Age(string path)
    {
        var old = Now.AddDays(-2).UtcDateTime;
        if (Directory.Exists(path))
        {
            Directory.SetLastWriteTimeUtc(path, old);
        }
        else
        {
            File.SetLastWriteTimeUtc(path, old);
        }
    }

    private void AgeAll(string relativeDir)
    {
        foreach (var file in Directory.GetFiles(Path.Combine(_dir, relativeDir), "*.json"))
        {
            Age(file);
        }
    }

    // --- Piso K: conserva siempre los últimos K aunque sean viejos ---

    [Fact]
    public void PisoK_ConservaUltimosK_AunqueTodosViejos()
    {
        // K+3 jobs, todos más viejos que el umbral (fechas escalonadas para determinismo).
        for (var i = 0; i < K + 3; i++)
        {
            WriteJob($"old-{i:D3}", "p1", Now.AddDays(-200 - i));
        }

        var result = _service.Sweep(Now, Settings());

        Assert.Equal(3, result.Jobs);          // solo los 3 más viejos
        Assert.Equal(K, JobFileCount());       // se conservan exactamente K
        Assert.False(_jobs.Exists("old-052")); // el más viejo, purgado
        Assert.True(_jobs.Exists("old-000"));  // el más reciente, conservado
    }

    [Fact]
    public void NuevosFueraDePiso_SeConservanPorUmbral()
    {
        // K+5 jobs, todos recientes (dentro del umbral): ninguno se purga aunque
        // 5 queden fuera del piso K.
        for (var i = 0; i < K + 5; i++)
        {
            WriteJob($"new-{i:D3}", "p1", Now.AddDays(-1 - i));
        }

        var result = _service.Sweep(Now, Settings());

        Assert.Equal(0, result.Jobs);
        Assert.Equal(K + 5, JobFileCount());
    }

    [Fact]
    public void UmbralYPiso_PurgaViejosFueraDePiso_ConservaNuevos()
    {
        // 50 nuevos (llenan el piso) + 5 viejos fuera de piso y fuera de umbral.
        for (var i = 0; i < K; i++)
        {
            WriteJob($"new-{i:D3}", "p1", Now.AddDays(-1 - i));
        }
        for (var i = 0; i < 5; i++)
        {
            WriteJob($"old-{i:D3}", "p1", Now.AddDays(-200 - i));
        }

        var result = _service.Sweep(Now, Settings());

        Assert.Equal(5, result.Jobs);
        Assert.Equal(K, JobFileCount());
        Assert.False(_jobs.Exists("old-000"));
        Assert.True(_jobs.Exists("new-000"));
    }

    // --- Exclusiones: Running, recon-ack, state ---

    [Fact]
    public void NoPurga_Running_NiReconAck_NiState()
    {
        // K+1 jobs done viejos + un Running aún más viejo (el más antiguo de todos).
        // Sin la regla Running se purgaría (fuera de piso y de umbral).
        for (var i = 0; i < K + 1; i++)
        {
            WriteJob($"old-{i:D3}", "p1", Now.AddDays(-100 - i));
        }
        WriteJob("running", "p1", Now.AddDays(-500), JobStatus.Running);
        // Partial sin FinishedAt: ingest parcial que sigue con SQL/Reconcile, también vivo.
        _jobs.Save(new Job { Id = "partial-live", PipelineId = "p1", Status = JobStatus.Partial, StartedAt = Now.AddDays(-501) });

        _reports.SaveAck("p1", "account", new ReconAck { AckPct = 1.0 });
        var stateDir = Path.Combine(_dir, "p1", "state");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(Path.Combine(stateDir, "state.json"), "{}");

        _service.Sweep(Now, Settings());

        Assert.True(_jobs.Exists("running"));                                            // Running intacto
        Assert.True(_jobs.Exists("partial-live"));                                       // Partial en curso intacto
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "recon-ack", "p1.json"))); // ack intacto
        Assert.True(File.Exists(Path.Combine(stateDir, "state.json")));                  // state intacto
    }

    // --- Cascada: runs y staging siguen al job ---

    [Fact]
    public void PurgaRunYStaging_DelJobPurgado_ConservaLosDelVivo()
    {
        for (var i = 0; i < K; i++)
        {
            WriteJob($"new-{i:D3}", "p1", Now.AddDays(-1 - i));
        }
        WriteJob("old", "p1", Now.AddDays(-300));

        var oldRun = WriteRun("p1", "old");
        var oldStaging = WriteStaging("old");
        var keepRun = WriteRun("p1", "new-000");
        var keepStaging = WriteStaging("new-000");
        var orphanStaging = WriteStaging("ghost"); // jobId sin job alguno
        Age(orphanStaging);

        var result = _service.Sweep(Now, Settings());

        Assert.False(Directory.Exists(oldRun));
        Assert.False(Directory.Exists(oldStaging));
        Assert.False(Directory.Exists(orphanStaging));
        Assert.True(Directory.Exists(keepRun));
        Assert.True(Directory.Exists(keepStaging));
        Assert.Equal(1, result.Runs);    // solo oldRun (keepRun queda; ghost no tiene run)
        Assert.Equal(2, result.Staging); // oldStaging + orphanStaging (ghost)
    }

    // El staging de un job que terminó en Error o Cancelled ya no lo lee nadie: se purga pasadas 24 h
    // aunque el job siga dentro de la retención. El de un fallo reciente o un job correcto se conserva.
    [Fact]
    public void StagingDeJobFallidoOCancelado_SePurgaPasadas24h_ElJobSeConserva()
    {
        WriteJob("failed-old", "p1", Now.AddHours(-25), JobStatus.Error);
        WriteJob("cancelled-old", "p1", Now.AddHours(-25), JobStatus.Cancelled);
        WriteJob("failed-recent", "p1", Now.AddHours(-1), JobStatus.Error);
        WriteJob("ok-old", "p1", Now.AddHours(-25));
        var failedOld = WriteStaging("failed-old");
        var cancelledOld = WriteStaging("cancelled-old");
        var failedRecent = WriteStaging("failed-recent");
        var okOld = WriteStaging("ok-old");

        var result = _service.Sweep(Now, Settings());

        Assert.False(Directory.Exists(failedOld));
        Assert.False(Directory.Exists(cancelledOld));
        Assert.True(Directory.Exists(failedRecent));
        Assert.True(Directory.Exists(okOld));
        Assert.Equal(2, result.Staging);
        Assert.Equal(4, JobFileCount());
    }

    // Esa purga corre siempre, también con la retención desactivada: el resto no se toca.
    [Fact]
    public void RetentionDeshabilitada_PurgaSoloElStagingDeJobsFallidosDeMasDe24h()
    {
        for (var i = 0; i < K + 10; i++)
        {
            WriteJob($"old-{i:D3}", "p1", Now.AddDays(-1000 - i));
        }
        WriteJob("failed-old", "p1", Now.AddHours(-25), JobStatus.Error);
        var failedOld = WriteStaging("failed-old");
        var failedRun = WriteRun("p1", "failed-old");
        var oldStaging = WriteStaging("old-000");
        var orphanStaging = WriteStaging("ghost");
        Age(orphanStaging);
        _reports.SaveReconcile(new ReconcileReport { Id = "recon-ghost", PipelineId = "p1", JobId = "ghost" });

        var result = _service.Sweep(Now, Settings(days: 0));

        Assert.False(Directory.Exists(failedOld));
        Assert.Equal(1, result.Total);
        Assert.Equal(K + 11, JobFileCount());
        Assert.True(Directory.Exists(failedRun));
        Assert.True(Directory.Exists(oldStaging));
        Assert.True(Directory.Exists(orphanStaging));
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "reconcile", "recon-ghost.json")));
    }

    // --- Reportes y tareas: huérfanos se purgan, los de un job vivo se conservan ---

    [Fact]
    public void ReportesYTareas_HuerfanosSePurgan_DelVivoSeConservan()
    {
        WriteJob("alive", "p1", Now.AddDays(-1)); // vivo (reciente)

        _reports.SaveReconcile(new ReconcileReport { Id = "recon-alive", PipelineId = "p1", JobId = "alive" });
        _reports.SaveDiff(new DiffReport { Id = "diff-alive", PipelineId = "p1", JobId = "alive" });
        var aliveTaskDir = Path.Combine(_dir, "tasks", "ingest", "done");
        WriteDoneTask("alive", "p1");

        _reports.SaveReconcile(new ReconcileReport { Id = "recon-ghost", PipelineId = "p1", JobId = "ghost" });
        _reports.SaveDiff(new DiffReport { Id = "diff-ghost", PipelineId = "p1", JobId = "ghost" });
        _reports.SaveRemediation(new ReconcileRemediation { Id = "rem1", PipelineId = "p1", Entity = "account", JobId = "ghost" });
        WriteDoneTask("ghost", "p1", PipelineStage.Sql);
        AgeAll("reports/reconcile");
        AgeAll("reports/diff");
        AgeAll("reports/remediation");
        AgeAll("tasks/sql/done");

        var result = _service.Sweep(Now, Settings());

        // Huérfanos (jobId 'ghost' sin job) purgados.
        Assert.False(File.Exists(Path.Combine(_dir, "reports", "reconcile", "recon-ghost.json")));
        Assert.False(File.Exists(Path.Combine(_dir, "reports", "diff", "diff-ghost.json")));
        Assert.False(File.Exists(Path.Combine(_dir, "reports", "remediation", "rem1.json")));
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "tasks", "sql", "done"), "*.json"));

        // Del job vivo, conservados.
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "reconcile", "recon-alive.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "diff", "diff-alive.json")));
        Assert.Single(Directory.GetFiles(aliveTaskDir, "*.json"));

        Assert.Equal(3, result.Reports); // recon-ghost + diff-ghost + rem1
        Assert.Equal(1, result.Tasks);   // ghost (sql)
        Assert.Equal(0, result.Jobs);    // 'alive' es reciente
    }

    // --- tasks/{stage}/error/: mismo tratamiento que done/ (antes solo se purgaba done) ---

    [Fact]
    public void ErrorTasks_HuerfanasSePurgan_DelVivoSeConservan()
    {
        WriteJob("alive", "p1", Now.AddDays(-1)); // vivo (reciente)

        var aliveErrorDir = Path.Combine(_dir, "tasks", "ingest", "error");
        WriteErrorTask("alive", "p1");
        WriteErrorTask("ghost", "p1", PipelineStage.Sql);
        AgeAll("tasks/sql/error");

        var result = _service.Sweep(Now, Settings());

        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "tasks", "sql", "error"), "*.json"));
        Assert.Single(Directory.GetFiles(aliveErrorDir, "*.json"));
        Assert.Equal(1, result.Tasks); // solo la de 'ghost' (sql)
    }

    // --- Interruptor: RetentionDays <= 0 no borra nada ---

    [Fact]
    public void RetentionDeshabilitada_NoBorraNada()
    {
        for (var i = 0; i < K + 10; i++)
        {
            WriteJob($"old-{i:D3}", "p1", Now.AddDays(-1000 - i));
        }
        WriteRun("p1", "old-000");
        WriteStaging("old-000");
        _reports.SaveReconcile(new ReconcileReport { Id = "recon-ghost", PipelineId = "p1", JobId = "ghost" });

        var result = _service.Sweep(Now, Settings(days: 0));

        Assert.Equal(0, result.Total);
        Assert.Equal(K + 10, JobFileCount());
        Assert.True(Directory.Exists(Path.Combine(_dir, "p1", "runs", "old-000")));
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "reconcile", "recon-ghost.json")));
    }

    // --- Un job ilegible (corrupto o a medio escribir) no deja huérfanos sus artefactos ---

    [Fact]
    public void JobIlegible_ConservaElJobYSusArtefactos()
    {
        File.WriteAllText(Path.Combine(_dir, "jobs", "broken.json"), "{ esto no es json");
        var run = WriteRun("p1", "broken");
        var staging = WriteStaging("broken");
        _reports.SaveReconcile(new ReconcileReport { Id = "recon-broken", PipelineId = "p1", JobId = "broken" });
        Age(run);
        Age(staging);
        AgeAll("reports/reconcile");

        var result = _service.Sweep(Now, Settings());

        Assert.Equal(0, result.Total);
        Assert.True(File.Exists(Path.Combine(_dir, "jobs", "broken.json")));
        Assert.True(Directory.Exists(run));
        Assert.True(Directory.Exists(staging));
        Assert.True(File.Exists(Path.Combine(_dir, "reports", "reconcile", "recon-broken.json")));
    }

    // --- Un artefacto reciente sin job puede ser de un job que se está creando: se conserva ---

    [Fact]
    public void HuerfanoReciente_SinJob_NoSePurga_ElViejoSi()
    {
        var recent = WriteStaging("being-created");
        Directory.SetLastWriteTimeUtc(recent, Now.AddMinutes(-5).UtcDateTime);
        var old = WriteStaging("ghost");
        Age(old);

        var result = _service.Sweep(Now, Settings());

        Assert.True(Directory.Exists(recent));
        Assert.False(Directory.Exists(old));
        Assert.Equal(1, result.Staging);
    }

    // --- Activity log: los archivos con más de RetentionDays se purgan, el activo nunca ---

    private string WriteActivityLog(string name, DateTimeOffset lastWrite)
    {
        var path = Path.Combine(_dir, "logs", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{}" + Environment.NewLine);
        File.SetLastWriteTimeUtc(path, lastWrite.UtcDateTime);
        return path;
    }

    [Fact]
    public void ActivityLog_ViejoSePurga_ElActivoYElRecienteSeConservan()
    {
        // El activo es el de este proceso: se crea escribiendo de verdad y se envejece igual que el viejo.
        _activity.LogSystem("test", "entrada");
        var active = Directory.GetFiles(Path.Combine(_dir, "logs"), "activity-*.jsonl").Single();
        File.SetLastWriteTimeUtc(active, Now.AddDays(-100).UtcDateTime);
        var old = WriteActivityLog("activity-dead-replica.1.jsonl", Now.AddDays(-100));
        var recent = WriteActivityLog("activity-other-replica.jsonl", Now.AddDays(-1));

        var result = _service.Sweep(Now, Settings(days: 90));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(active));
        Assert.True(File.Exists(recent));
        Assert.Equal(1, result.ActivityLogs);
    }

    // A1 (3b): el registro de actividad tiene su propia retención (AuditRetentionDays, mínimo 90):
    // desactivar la purga de jobs ya no lo deja sin purgar, y bajar RetentionDays ya no lo borra.
    // Los diarios se purgan por el día del nombre (no por la última escritura) cuando el día entero
    // queda antes del corte; los de antes del nombre por día, por su última escritura.
    [Fact]
    public void ActivityLog_ConRetentionDaysA0_SePurgaPorSuPropiaRetencion()
    {
        // Now - 90 días = 2025-10-03 00:00Z: el 2 de octubre queda entero antes del corte, el 3 no.
        var dayOut = WriteActivityLog("activity-dead-replica-20251002.jsonl", Now);
        var dayIn = WriteActivityLog("activity-dead-replica-20251003.jsonl", Now.AddDays(-1000));
        var legacyOut = WriteActivityLog("activity-dead-replica.jsonl", Now.AddDays(-100));
        var legacyIn = WriteActivityLog("activity-dead-replica.1.jsonl", Now.AddDays(-10));

        var result = _service.Sweep(Now, Settings(days: 0));

        Assert.False(File.Exists(dayOut));
        Assert.True(File.Exists(dayIn));
        Assert.False(File.Exists(legacyOut));
        Assert.True(File.Exists(legacyIn));
        Assert.Equal(2, result.ActivityLogs);
        Assert.Equal(2, result.Total);
    }

    // settings.json puede traer menos de 90 (editado a mano): la traza nunca se purga antes de 90 días.
    [Fact]
    public void ActivityLog_NuncaSePurgaAntesDe90Dias_AunqueSettingsDigaMenos()
    {
        var day61 = WriteActivityLog("activity-dead-replica-20251101.jsonl", Now);
        var legacy60 = WriteActivityLog("activity-dead-replica.jsonl", Now.AddDays(-60));
        var day91 = WriteActivityLog("activity-dead-replica-20251002.jsonl", Now);

        var result = _service.Sweep(Now, new AppSettings { RetentionDays = 7, AuditRetentionDays = 30 });

        Assert.True(File.Exists(day61));
        Assert.True(File.Exists(legacy60));
        Assert.False(File.Exists(day91));
        Assert.Equal(1, result.ActivityLogs);
    }

    // Por encima del mínimo, manda AuditRetentionDays (y no RetentionDays).
    [Fact]
    public void ActivityLog_UnaRetencionMayorQue90SeRespeta()
    {
        // Now - 120 días = 2025-09-03 00:00Z.
        var kept = WriteActivityLog("activity-dead-replica-20251002.jsonl", Now);
        var purged = WriteActivityLog("activity-dead-replica-20250902.jsonl", Now);

        var result = _service.Sweep(Now, new AppSettings { RetentionDays = 90, AuditRetentionDays = 120 });

        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(purged));
        Assert.Equal(1, result.ActivityLogs);
    }

    // El barrido escribe su propia entrada en el archivo del día: ese archivo (aunque su última
    // escritura parezca antiquísima) no se purga, y la entrada queda junto a las anteriores del día.
    [Fact]
    public void ActivityLog_ElArchivoDelDiaEnCursoNoSeBorra_YRecibeLaEntradaDelBarrido()
    {
        var opts = Options.Create(new AppOptions { DataDir = _dir });
        var activity = new ActivityLogStore(opts, new FixedTime(Now.AddHours(10)));
        var service = new RetentionService(opts, activity, NullLogger<RetentionService>.Instance);
        activity.LogSystem("test", "entrada de hoy");
        var today = Path.Combine(_dir, "logs", $"activity-{Environment.MachineName}-20260101.jsonl");
        Assert.True(File.Exists(today));
        File.SetLastWriteTimeUtc(today, Now.AddDays(-1000).UtcDateTime);
        var old = WriteActivityLog("activity-dead-replica-20250101.jsonl", Now);

        var result = service.Sweep(Now.AddHours(10), Settings());

        Assert.Equal(1, result.ActivityLogs);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(today));
        var lines = File.ReadAllLines(today);
        Assert.Equal(2, lines.Length);
        Assert.Contains("entrada de hoy", lines[0]);
        Assert.Contains("retention.sweep", lines[1]);
    }

    // La purga del registro pasa por el mismo conteo de fallos que el resto del barrido.
    [WindowsFact]
    public void ActivityLog_FalloAlBorrarUnDiario_SeCuentaYSeAvisa()
    {
        var locked = WriteActivityLog("activity-dead-replica-20250101.jsonl", Now);
        var logger = new CapturingLogger();
        var service = new RetentionService(Options.Create(new AppOptions { DataDir = _dir }), _activity, logger);

        RetentionSweepResult result;
        using (File.Open(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = service.Sweep(Now, Settings());
        }

        Assert.Equal(0, result.ActivityLogs);
        Assert.Equal(1, result.Failed);
        Assert.True(File.Exists(locked));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        var entry = Assert.Single(SweepEntries());
        Assert.Equal("warning", entry.Level);
        Assert.Equal("Activity.Retention.SweepFailures", entry.MessageKey);
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // --- Fallos de borrado: se cuentan y se ven (log de warning y entrada de actividad de aviso) ---

    private sealed class CapturingLogger : ILogger<RetentionService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private List<ActivityLogEntry> SweepEntries() =>
        _activity.Query(new ActivityLogFilter()).Where(e => e.Action == "retention.sweep").ToList();

    [WindowsFact]
    public void FalloDeBorrado_SinNadaBorrado_SeCuentaYSeAvisa()
    {
        // Staging huérfano con un archivo abierto en exclusiva: en Windows Directory.Delete falla.
        var locked = WriteStaging("ghost");
        Age(locked);
        var logger = new CapturingLogger();
        var service = new RetentionService(Options.Create(new AppOptions { DataDir = _dir }), _activity, logger);

        RetentionSweepResult result;
        using (File.Open(Path.Combine(locked, "00000.parquet"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            result = service.Sweep(Now, Settings());
        }

        Assert.Equal(0, result.Total);
        Assert.Equal(1, result.Failed);
        Assert.True(Directory.Exists(locked));
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("1", warning.Message);
        var entry = Assert.Single(SweepEntries());
        Assert.Equal("warning", entry.Level);
        Assert.Equal("Activity.Retention.SweepFailures", entry.MessageKey);
    }

    [Fact]
    public void SinFallos_ConBorrados_EscribeLaEntradaDeSiempre()
    {
        var orphan = WriteStaging("ghost");
        Age(orphan);
        var logger = new CapturingLogger();
        var service = new RetentionService(Options.Create(new AppOptions { DataDir = _dir }), _activity, logger);

        var result = service.Sweep(Now, Settings());

        Assert.Equal(1, result.Staging);
        Assert.Equal(0, result.Failed);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        var entry = Assert.Single(SweepEntries());
        Assert.Equal("info", entry.Level);
        Assert.Equal("Activity.Retention.Sweep", entry.MessageKey);
    }

    [Fact]
    public void SinFallos_SinBorrados_NoEscribeNada()
    {
        WriteJob("alive", "p1", Now.AddDays(-1));

        var result = _service.Sweep(Now, Settings());

        Assert.Equal(0, result.Total);
        Assert.Equal(0, result.Failed);
        Assert.Empty(SweepEntries());
    }

    // --- Descargas a medias de la caché de consolidados: el proceso murió mientras bajaba ---

    // Un kill no se puede simular: lo que deja es un .tmp que nadie vuelve a escribir.
    private string WriteCacheFile(DateTimeOffset lastWrite, params string[] underCache)
    {
        var path = Path.Combine([_dir, "cache", .. underCache]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        File.SetLastWriteTimeUtc(path, lastWrite.UtcDateTime);
        return path;
    }

    [Theory]
    [InlineData(90)]
    [InlineData(0)]
    public void DescargaAMediasDeLaCache_SePurgaPasadas24h_TambienConLaPurgaDesactivada(int retentionDays)
    {
        var stale = WriteCacheFile(Now.AddHours(-25), "consolidated", "p1", "account.parquet.tmp");
        var recent = WriteCacheFile(Now.AddHours(-23), "consolidated", "p1", "contact.parquet.tmp");
        var copy = WriteCacheFile(Now.AddDays(-400), "consolidated", "p1", "account.parquet");
        var metadata = WriteCacheFile(Now.AddDays(-400), "consolidated", "p1", "account.parquet.json");
        var elsewhere = WriteCacheFile(Now.AddDays(-400), "other", "p1", "account.parquet.tmp");

        Assert.Equal([stale], _service.Plan(Now, Settings(retentionDays)).CacheTempFiles);
        var result = _service.Sweep(Now, Settings(retentionDays));

        Assert.Equal(1, result.CacheTemps);
        Assert.Equal(1, result.Total);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(stale));
        Assert.All([recent, copy, metadata, elsewhere], kept => Assert.True(File.Exists(kept), kept));
        var entry = Assert.Single(SweepEntries());
        Assert.Equal("info", entry.Level);
        Assert.Equal("Activity.Retention.CacheTemps", entry.MessageKey);

        // La caché de esa tabla sigue funcionando: publicar un consolidado deja su copia, sin .tmp.
        var published = Path.Combine(_dir, "published.parquet");
        File.WriteAllText(published, "new");
        var cache = new Sluice.Portal.Services.Pipeline.ConsolidatedCache(_dir);
        cache.Store("p1", "account", published, new Sluice.Portal.Services.Adls.ParquetFileProperties("\"e2\"", 3));
        Assert.Equal("new", File.ReadAllText(cache.GetPath("p1", "account")));
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public void DescargaAMediasDeLaCache_JuntoAOtrosBorrados_TieneSuPropiaEntrada()
    {
        var stale = WriteCacheFile(Now.AddDays(-3), "consolidated", "p2", "contact.parquet.tmp");
        var orphan = WriteStaging("ghost");
        Age(orphan);

        var result = _service.Sweep(Now, Settings());

        Assert.Equal((1, 1, 2), (result.Staging, result.CacheTemps, result.Total));
        Assert.False(File.Exists(stale));
        Assert.Equal(["Activity.Retention.Sweep", "Activity.Retention.CacheTemps"], SweepEntries().Select(e => e.MessageKey).Order().Reverse());
    }

    [Fact]
    public void SinCarpetaDeCache_ElPlanNoFalla()
    {
        var cacheDir = Path.Combine(_dir, "cache");
        if (Directory.Exists(cacheDir))
        {
            Directory.Delete(cacheDir, recursive: true);
        }

        Assert.Empty(_service.Plan(Now, Settings()).CacheTempFiles);
        Assert.Empty(_service.Plan(Now, Settings(days: 0)).CacheTempFiles);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp */ }
    }
}
