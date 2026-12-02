using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Workers;

namespace Sluice.Portal.Tests;

// Latido del lease. Antes un solo fallo de HeartbeatAsync salía del bucle (el catch estaba
// fuera del while) y el stage seguía corriendo sin lease: otra réplica lo reclamaba y lo
// ejecutaba en paralelo. Y un latido que devolvía null (la tarea ya no es nuestra) se ignoraba.
public sealed class WorkerHostServiceHeartbeatTests : IDisposable
{
    private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(10);
    private readonly string _dataDir;

    public WorkerHostServiceHeartbeatTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-heartbeat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task HeartbeatLoop_survives_a_transient_failure_and_keeps_renewing()
    {
        var tasks = new ScriptedHeartbeatTaskStore(failFirst: true, returnNullFrom: int.MaxValue);
        var leaseLost = false;
        using var cts = new CancellationTokenSource();

        var loop = CreateHost(tasks).HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost = true, () => { }, cts.Token, FastInterval);
        await tasks.WaitForCallsAsync(3);
        cts.Cancel();
        await loop;

        Assert.False(leaseLost);
    }

    [Fact]
    public async Task HeartbeatLoop_reports_lease_lost_when_the_task_is_no_longer_ours()
    {
        var tasks = new ScriptedHeartbeatTaskStore(failFirst: false, returnNullFrom: 2);
        var leaseLost = false;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await CreateHost(tasks).HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost = true, () => { }, cts.Token, FastInterval);

        Assert.True(leaseLost);
        Assert.False(cts.IsCancellationRequested); // terminó solo, no por el timeout
    }

    // Job cancelado: el latido avisa una sola vez para detener el stage y sigue renovando el lease
    // hasta que se detiene de verdad. Si dejara de renovarlo, un stage que tarda en cortar pasaría
    // de los 120 s del lease y el pipeline parecería libre mientras aún escribe.
    [Fact]
    public async Task HeartbeatLoop_keeps_renewing_after_signalling_a_cancelled_job()
    {
        var options = Options.Create(new AppOptions { DataDir = _dataDir });
        new JobService(new JobStore(options)).Create(new Job { Id = "job-1", PipelineId = "p", Status = JobStatus.Cancelled });
        var tasks = new ScriptedHeartbeatTaskStore(failFirst: false, returnNullFrom: int.MaxValue);
        var signals = 0;
        using var cts = new CancellationTokenSource();

        var loop = CreateHost(tasks).HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => { }, () => signals++, cts.Token, FastInterval);
        await tasks.WaitForCallsAsync(4);
        cts.Cancel();
        await loop;

        Assert.Equal(1, signals);
    }

    // Fallos SEGUIDOS de renovación (IO sostenido, lock ocupado): antes se reintentaba para siempre,
    // el lease vencía y otra réplica ejecutaba la misma etapa en paralelo. Al llegar al tope se
    // abandona el stage por la misma vía que un lease perdido.
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task HeartbeatLoop_abandons_the_stage_after_max_consecutive_failures(int maxFailures)
    {
        var tasks = new FailingHeartbeatTaskStore(_ => true);
        var leaseLost = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await CreateHost(tasks, new AppOptions { DataDir = _dataDir, HeartbeatMaxFailures = maxFailures })
            .HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost++, () => { }, cts.Token, FastInterval);

        Assert.Equal(1, leaseLost);
        Assert.Equal(maxFailures, tasks.Calls);
        Assert.False(cts.IsCancellationRequested); // terminó solo, no por el timeout
    }

    [Fact]
    public async Task HeartbeatLoop_keeps_renewing_with_one_failure_less_than_the_limit()
    {
        var tasks = new FailingHeartbeatTaskStore(call => call <= 2);
        var leaseLost = false;
        using var cts = new CancellationTokenSource();

        var loop = CreateHost(tasks, new AppOptions { DataDir = _dataDir, HeartbeatMaxFailures = 3 })
            .HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost = true, () => { }, cts.Token, FastInterval);
        await tasks.WaitForCallsAsync(5);
        cts.Cancel();
        await loop;

        Assert.False(leaseLost);
    }

    // Solo cuentan los fallos seguidos: un latido correcto entre medias reinicia la cuenta.
    [Fact]
    public async Task HeartbeatLoop_resets_the_failure_count_after_a_successful_renewal()
    {
        var tasks = new FailingHeartbeatTaskStore(call => call % 2 == 1); // fallo, ok, fallo, ok...
        var leaseLost = false;
        using var cts = new CancellationTokenSource();

        var loop = CreateHost(tasks, new AppOptions { DataDir = _dataDir, HeartbeatMaxFailures = 2 })
            .HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost = true, () => { }, cts.Token, FastInterval);
        await tasks.WaitForCallsAsync(7);
        cts.Cancel();
        await loop;

        Assert.False(leaseLost);
    }

    // De punta a punta: el valor sale de HEARTBEAT_MAX_FAILURES; sin la variable, el defecto es 2
    // (un tercio del lease de margen antes de que venza); un valor < 1 no apaga la protección.
    [Theory]
    [InlineData("1", 1)]
    [InlineData(null, 2)]
    [InlineData("0", 1)]
    [InlineData("-5", 1)]
    public async Task HeartbeatLoop_honours_HEARTBEAT_MAX_FAILURES(string? configured, int expectedCalls)
    {
        var values = new Dictionary<string, string?> { ["DATA_DIR"] = _dataDir };
        if (configured is not null)
        {
            values["HEARTBEAT_MAX_FAILURES"] = configured;
        }

        var options = AppOptionsConfiguration.Load(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var tasks = new FailingHeartbeatTaskStore(_ => true);
        var leaseLost = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await CreateHost(tasks, options)
            .HeartbeatLoopAsync("task-1", PipelineStage.Ingest, "worker-1", "job-1", () => leaseLost++, () => { }, cts.Token, FastInterval);

        Assert.Equal(1, leaseLost);
        Assert.Equal(expectedCalls, tasks.Calls);
        Assert.False(cts.IsCancellationRequested);
    }

    [Fact]
    public void HeartbeatMaxFailures_defaults_to_two()
    {
        Assert.Equal(2, new AppOptions().HeartbeatMaxFailures);
        Assert.Equal(2, AppOptionsConfiguration.Load(new ConfigurationBuilder().Build()).HeartbeatMaxFailures);
    }

    private WorkerHostService CreateHost(ITaskStore tasks, AppOptions? appOptions = null)
    {
        var options = Options.Create(appOptions ?? new AppOptions { DataDir = _dataDir });
        // Las dependencias que el latido no usa van a null: el test ejercita solo ese bucle.
        return new WorkerHostService(
            options,
            tasks,
            null!,
            null!,
            null!,
            null!,
            new WorkerRegistry(options),
            new JobService(new JobStore(options)),
            new SettingsStore(options),
            null!,
            null!,
            NullLogger<WorkerHostService>.Instance,
            null!);
    }

    // HeartbeatAsync guionizado: opcionalmente falla la primera llamada y devuelve null (tarea
    // perdida) a partir de la llamada N (1-based); el resto renueva el lease.
    private sealed class ScriptedHeartbeatTaskStore(bool failFirst, int returnNullFrom) : ITaskStore
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task WaitForCallsAsync(int expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Calls < expected)
            {
                Assert.True(DateTime.UtcNow < deadline, $"El latido se detuvo tras {Calls} llamada(s).");
                await Task.Delay(10);
            }
        }

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (failFirst && call == 1)
            {
                throw new IOException("simulated transient lock");
            }

            return Task.FromResult<PipelineTask?>(call >= returnNullFrom
                ? null
                : new PipelineTask { Id = taskId, Stage = stage, PipelineId = "p", JobId = "j", ClaimedBy = workerId });
        }

        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => 0;
        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
    }

    // HeartbeatAsync que lanza en las llamadas (1-based) que indique failsOn y renueva en el resto.
    private sealed class FailingHeartbeatTaskStore(Func<int, bool> failsOn) : ITaskStore
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public async Task WaitForCallsAsync(int expected)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (Calls < expected)
            {
                Assert.True(DateTime.UtcNow < deadline, $"El latido se detuvo tras {Calls} llamada(s).");
                await Task.Delay(10);
            }
        }

        public Task<PipelineTask?> HeartbeatAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            if (failsOn(call))
            {
                throw new IOException("simulated sustained IO failure");
            }

            return Task.FromResult<PipelineTask?>(new PipelineTask { Id = taskId, Stage = stage, PipelineId = "p", JobId = "j", ClaimedBy = workerId });
        }

        public Task EnqueueAsync(PipelineTask task, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PipelineTask?> TryClaimAsync(PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> GetAsync(string taskId, PipelineStage stage, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> CompleteAsync(string taskId, PipelineStage stage, string workerId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task<PipelineTask?> FailAsync(string taskId, PipelineStage stage, string workerId, string error, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
        public Task ReclaimExpiredLeasesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public int CountByStatus(PipelineStage stage, PipelineTaskStatus status) => 0;
        public Task<int> CancelJobTasksAsync(string jobId, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task<PipelineTask?> FindLiveClaimAsync(string pipelineId, CancellationToken cancellationToken = default) => Task.FromResult<PipelineTask?>(null);
    }
}
