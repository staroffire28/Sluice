using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// El registro de workers (DATA_DIR/workers/{id}.json) es solo la señal de vida del Panel. Antes, un
// fallo al escribirlo (restore sin chown, permisos) tumbaba el host: el SetIdle inicial y el Touch
// del bucle estaban fuera de cualquier try (BackgroundService con StopHost: cae todo el portal en
// modo local), el RegisterHeartbeat al reclamar impedía ejecutar la tarea reclamada (y se repetía al
// reclamarla de nuevo), y el SetIdle del finally enmascaraba el resultado de la etapa.
//
// Se rompe de verdad la escritura de dos formas, una por familia de excepción:
// - WorkersPathIsAFile: un fichero llamado 'workers' donde va el directorio -> IOException.
// - WorkerFileNotWritable: en Windows, el {id}.json con atributo de solo lectura (sobrescribirlo da
//   UnauthorizedAccessException; Touch no falla, el atributo no impide cambiar la fecha); fuera de
//   Windows, el directorio 'workers' sin permiso de escritura (crear el .tmp da
//   UnauthorizedAccessException salvo como root).
// Cada test sondea antes la rotura: si en el entorno no se reproduce, falla diciéndolo.
public sealed class WorkerHostRegistryWriteFailureTests : IDisposable
{
    private const string WorkerId = "w1";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-registry-failure-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly SettingsStore _settings;
    private readonly JobService _jobs;
    private readonly TaskStore _tasks;
    private readonly RecordingRouter _router = new();
    private readonly ListLogger _logger = new();

    public WorkerHostRegistryWriteFailureTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir, WorkerId = WorkerId });
        _settings = new SettingsStore(_options);
        _jobs = new JobService(new JobStore(_options));
        _tasks = new TaskStore(_options, _settings);
    }

    public enum Breakage
    {
        WorkersPathIsAFile,
        WorkerFileNotWritable,
    }

    private string WorkersDir => Path.Combine(_dataDir, "workers");
    private string WorkerFile => Path.Combine(WorkersDir, WorkerId + ".json");

    public void Dispose()
    {
        Repair();
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    // 1. Registro no escribible desde el arranque: ExecuteAsync no termina y procesa tareas.
    [Theory]
    [InlineData(Breakage.WorkersPathIsAFile)]
    [InlineData(Breakage.WorkerFileNotWritable)]
    public async Task Host_keeps_running_and_processing_when_the_registry_is_not_writable_from_start(Breakage breakage)
    {
        Break(breakage);
        await EnqueueJobAsync("job-1", "task-1");
        var ingest = new RecordingIngestExecutor();
        using var host = CreateHost(ingest);

        await host.StartAsync(CancellationToken.None);
        try
        {
            // El bucle hace un tick cada 2 s reales: se espera a la tarea o a que el host muera.
            await Task.WhenAny(ingest.Received.Task, host.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(15)));

            Assert.False(host.ExecuteTask!.IsCompleted, $"El host terminó: {host.ExecuteTask.Exception?.GetBaseException()}");
            Assert.True(ingest.Received.Task.IsCompleted, "El host no llegó a ejecutar la tarea encolada.");
            await WaitUntilAsync(() => _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done) == 1);
            Assert.False(host.ExecuteTask.IsCompleted);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }

        Assert.False(host.ExecuteTask!.IsFaulted, $"El host terminó con error: {host.ExecuteTask.Exception?.GetBaseException()}");
    }

    // Ocioso, sin fichero del worker (falló el SetIdle que lo creaba): al repararse, el bucle lo
    // vuelve a escribir entero. Un Touch no lo crearía y el worker no volvería al Panel hasta
    // reclamar una tarea (y la "recuperación" sería falsa).
    [Fact]
    public async Task Idle_loop_rewrites_the_worker_entry_once_the_registry_is_writable_again()
    {
        Break(Breakage.WorkersPathIsAFile);
        using var host = CreateHost(new RecordingIngestExecutor());

        await host.StartAsync(CancellationToken.None);
        try
        {
            // El aviso sale del SetIdle inicial; se repara antes del primer tick (2 s).
            await WaitUntilAsync(() => _logger.Entries.Any(e => e.Level == LogLevel.Warning));
            Repair();

            await WaitUntilAsync(() => File.Exists(WorkerFile));
            var status = Assert.Single(new WorkerRegistry(_options).ListAll());
            Assert.Equal(WorkerState.Idle, status.Status);
            Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
            await WaitUntilAsync(() => _logger.Entries.Any(e => e.Level == LogLevel.Information && e.Message.Contains("vuelve a escribirse")));
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    // 2. Registro no escribible: la tarea reclamada se ejecuta, se completa y avanza el job.
    [Theory]
    [InlineData(Breakage.WorkersPathIsAFile)]
    [InlineData(Breakage.WorkerFileNotWritable)]
    public async Task Claimed_task_runs_and_completes_when_the_registry_is_not_writable(Breakage breakage)
    {
        Break(breakage);
        await EnqueueJobAsync("job-1", "task-1");
        var ingest = new RecordingIngestExecutor();

        await CreateHost(ingest).ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["task-1"], ingest.Executed);
        Assert.Equal(1, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done));
        Assert.Equal(0, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Claimed));
        Assert.Equal(["task-1"], _router.Routed.Select(t => t.Id));
        Assert.Equal(JobStatus.Running, _jobs.Get("job-1")!.Status);
    }

    // 3. El registro se rompe durante la etapa: el SetIdle del finally falla, pero el resultado de la
    // etapa (completada y enrutada, o fallida con su propio mensaje) no cambia ni se propaga nada.
    [Theory]
    [InlineData(Breakage.WorkersPathIsAFile, false)]
    [InlineData(Breakage.WorkersPathIsAFile, true)]
    [InlineData(Breakage.WorkerFileNotWritable, false)]
    [InlineData(Breakage.WorkerFileNotWritable, true)]
    public async Task Failing_final_SetIdle_does_not_change_the_stage_result(Breakage breakage, bool stageFails)
    {
        await EnqueueJobAsync("job-1", "task-1");
        Exception? breakError = null;
        var ingest = new RecordingIngestExecutor((_, _) =>
        {
            // Dentro del stage, un fallo al romper el registro lo tragaría el catch de la etapa.
            breakError = Record.Exception(() => Break(breakage));
            return stageFails ? throw new InvalidOperationException("fallo propio del ingest") : Task.CompletedTask;
        });

        await CreateHost(ingest).ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Null(breakError);

        if (stageFails)
        {
            var failed = await _tasks.GetAsync("task-1", PipelineStage.Ingest);
            Assert.Equal(PipelineTaskStatus.Error, failed!.Status);
            Assert.Equal("fallo propio del ingest", failed.ErrorMessage);
            Assert.Empty(_router.Routed);
            var job = _jobs.Get("job-1")!;
            Assert.Equal(JobStatus.Error, job.Status);
            Assert.Equal("error", job.StageStatus["ingest"]);
        }
        else
        {
            Assert.Equal(1, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done));
            Assert.Equal(["task-1"], _router.Routed.Select(t => t.Id));
            Assert.Equal(JobStatus.Running, _jobs.Get("job-1")!.Status);
        }
    }

    // 4. Un solo aviso mientras dura el fallo (aunque haya varias escrituras y latidos por medio) y,
    // al volver a ser escribible, el fichero del worker se reescribe y se registra la recuperación.
    [Theory]
    [InlineData(Breakage.WorkersPathIsAFile)]
    [InlineData(Breakage.WorkerFileNotWritable)]
    public async Task Warns_once_while_failing_and_logs_the_recovery_when_writes_work_again(Breakage breakage)
    {
        var expected = Break(breakage);
        // El stage dura varios latidos: un Touch sin efecto (no hay fichero que tocar) no debe
        // contarse como recuperación, o el log alternaría aviso y recuperación sin fin.
        var ingest = new RecordingIngestExecutor((_, ct) => Task.Delay(TimeSpan.FromMilliseconds(150), ct));
        var host = CreateHost(ingest);
        host.HeartbeatInterval = TimeSpan.FromMilliseconds(20);

        await EnqueueJobAsync("job-1", "task-1");
        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await EnqueueJobAsync("job-2", "task-2");
        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        var warning = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.IsAssignableFrom(expected, warning.Exception);
        Assert.Contains(WorkerId, warning.Message);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Information);

        Repair();
        var beforeRecovery = DateTimeOffset.UtcNow;
        await EnqueueJobAsync("job-3", "task-3");
        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["task-1", "task-2", "task-3"], ingest.Executed);
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Warning);
        var recovery = Assert.Single(_logger.Entries, e => e.Level == LogLevel.Information);
        Assert.Contains(WorkerId, recovery.Message);
        var status = Assert.Single(new WorkerRegistry(_options).ListAll());
        Assert.Equal(WorkerId, status.Id);
        Assert.Equal(WorkerState.Idle, status.Status);
        Assert.True(status.Since >= beforeRecovery, "El fichero del worker no se reescribió tras recuperarse.");
    }

    // El Touch del latido falla sin permiso para cambiar la fecha del json (en Linux, un fichero de
    // otro usuario tras un restore sin chown): antes saltaba la comprobación de job cancelado que va
    // detrás (cancelar desde la UI no detenía la etapa) y contaba como fallo del latido. Se reproduce
    // en Windows con una ACL que deniega WriteAttributes.
    [WindowsFact]
    public async Task Heartbeat_still_sees_a_cancelled_job_when_touching_the_registry_fails()
    {
        await EnqueueJobAsync("job-1", "task-1");
        Exception? breakError = null;
        var ingest = new RecordingIngestExecutor(async (_, ct) =>
        {
            // El RegisterHeartbeat al reclamar ya escribió bien: solo falla el Touch del latido.
            breakError = Record.Exception(BreakTouch);
            var job = _jobs.Get("job-1")!;
            _jobs.Update(job.Id, job with { Status = JobStatus.Cancelled });
            await Task.Delay(Timeout.Infinite, ct);
        });
        var host = CreateHost(ingest);
        host.HeartbeatInterval = TimeSpan.FromMilliseconds(20);

        await host.ProcessStageAsync(PipelineStage.Ingest, WorkerId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(breakError);
        Assert.True(ingest.Cancelled);
        Assert.Equal(1, _tasks.CountByStatus(PipelineStage.Ingest, PipelineTaskStatus.Done));
        Assert.Empty(_router.Routed);
    }

    // Rompe la escritura del registro y devuelve el tipo de excepción que produce de verdad.
    private Type Break(Breakage breakage)
    {
        Type expected;
        switch (breakage)
        {
            case Breakage.WorkersPathIsAFile:
                if (Directory.Exists(WorkersDir))
                {
                    Directory.Delete(WorkersDir, recursive: true);
                }

                File.WriteAllText(WorkersDir, "no soy un directorio");
                expected = typeof(IOException);
                break;
            case Breakage.WorkerFileNotWritable:
                new WorkerRegistry(_options).SetIdle(WorkerId, PipelineStage.Ingest);
                if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(WorkerFile, FileAttributes.ReadOnly);
                }
                else
                {
                    File.SetUnixFileMode(WorkersDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                }

                expected = typeof(UnauthorizedAccessException);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(breakage));
        }

        var probe = Record.Exception(() => new WorkerRegistry(_options).SetIdle(WorkerId, PipelineStage.Ingest));
        if (probe is null)
        {
            Assert.Fail($"No se reproduce la rotura {breakage} en este entorno ({RuntimeInformation.OSDescription}): la escritura del registro funcionó y el test no comprobaría nada.");
        }

        Assert.IsAssignableFrom(expected, probe);
        return expected;
    }

    // Deja el json en un estado en que Touch lanza: en Windows, una ACL que deniega WriteAttributes al
    // usuario actual (el atributo de solo lectura no basta). Fuera de Windows haría falta un fichero
    // de otro usuario (root): el test lo dice en vez de pasar en falso.
    private void BreakTouch()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Fail($"No se reproduce un Touch fallido en este entorno ({RuntimeInformation.OSDescription}).");
            return;
        }

        var file = new FileInfo(WorkerFile);
        var acl = file.GetAccessControl();
        acl.AddAccessRule(DenyWriteAttributes());
        file.SetAccessControl(acl);
        var probe = Record.Exception(() => new WorkerRegistry(_options).Touch(WorkerId));
        Assert.IsType<UnauthorizedAccessException>(probe);
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyWriteAttributes() =>
        new(WindowsIdentity.GetCurrent().User!, FileSystemRights.WriteAttributes, AccessControlType.Deny);

    private void Repair()
    {
        if (File.Exists(WorkersDir))
        {
            File.Delete(WorkersDir);
        }

        if (Directory.Exists(WorkersDir))
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(WorkersDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            foreach (var path in Directory.GetFiles(WorkersDir))
            {
                if (OperatingSystem.IsWindows())
                {
                    // Primero la ACL: con WriteAttributes denegado tampoco se podría quitar el atributo.
                    var file = new FileInfo(path);
                    var acl = file.GetAccessControl();
                    if (acl.RemoveAccessRule(DenyWriteAttributes()))
                    {
                        file.SetAccessControl(acl);
                    }
                }

                File.SetAttributes(path, FileAttributes.Normal);
            }
        }
    }

    private async Task EnqueueJobAsync(string jobId, string taskId)
    {
        _jobs.Create(new Job
        {
            Id = jobId,
            PipelineId = "pipe-" + jobId,
            Type = JobType.Incremental,
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StageStatus = new() { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        await _tasks.EnqueueAsync(new PipelineTask { Id = taskId, Stage = PipelineStage.Ingest, PipelineId = "pipe-" + jobId, JobId = jobId });
    }

    private WorkerHostService CreateHost(IIngestExecutor ingest) =>
        new(
            _options,
            _tasks,
            _router,
            ingest,
            null!,
            null!,
            new WorkerRegistry(_options),
            _jobs,
            _settings,
            new PipelineStore(_options),
            new AlertService(_options, _settings, NullLogger<AlertService>.Instance, new RecordingHttpClientFactory(new RecordingWebhookHandler())),
            _logger,
            new RecordingActivityLog());

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "La condición no se cumplió a tiempo.");
            await Task.Delay(20);
        }
    }

    private sealed class RecordingIngestExecutor(Func<PipelineTask, CancellationToken, Task>? body = null) : IIngestExecutor
    {
        private readonly object _lock = new();
        private readonly List<string> _executed = [];

        public TaskCompletionSource<PipelineTask> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Cancelled { get; private set; }

        public IReadOnlyList<string> Executed
        {
            get { lock (_lock) { return [.. _executed]; } }
        }

        public async Task ExecuteAsync(PipelineTask task, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _executed.Add(task.Id);
            }

            Received.TrySetResult(task);
            if (body is null)
            {
                return;
            }

            try
            {
                await body(task, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
        }
    }

    private sealed class RecordingRouter : IStageRouter
    {
        private readonly object _lock = new();
        private readonly List<PipelineTask> _routed = [];

        public IReadOnlyList<PipelineTask> Routed
        {
            get { lock (_lock) { return [.. _routed]; } }
        }

        public Task RouteCompletedTaskAsync(PipelineTask completed, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                _routed.Add(completed);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ListLogger : ILogger<WorkerHostService>
    {
        private readonly object _lock = new();
        private readonly List<(LogLevel Level, string Message, Exception? Exception)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message, Exception? Exception)> Entries
        {
            get { lock (_lock) { return [.. _entries]; } }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lock)
            {
                _entries.Add((logLevel, formatter(state, exception), exception));
            }
        }
    }
}
