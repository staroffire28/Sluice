using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// A1 (3c): una escritura del registro de actividad que fallaba (disco lleno, volumen de solo
// lectura) se tragaba en un catch vacío. Ahora deja un error en el log del proceso al primer fallo y
// después como mucho cada 5 minutos, con las entradas perdidas; al recuperarse, se rearma. Para
// provocar el fallo, logs/ se sustituye por un fichero.
public sealed class ActivityLogWriteFailureTests : IDisposable
{
    private const string FailureText = "No se puede escribir el registro de actividad";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-actlog-fail-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 17, 10, 0, 0, TimeSpan.Zero));
    private readonly ListLogger _logger = new();
    private readonly ActivityLogStore _log;

    public ActivityLogWriteFailureTests()
    {
        Directory.CreateDirectory(_dataDir);
        // Sin la espera de 25 ms de cada reintento.
        _log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }), _time, _logger) { RetryWait = () => { } };
    }

    public void Dispose()
    {
        if (File.Exists(LogsDir))
        {
            File.Delete(LogsDir);
        }

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private string LogsDir => Path.Combine(_dataDir, "logs");

    private void BreakLogs()
    {
        if (Directory.Exists(LogsDir))
        {
            Directory.Delete(LogsDir, recursive: true);
        }

        File.WriteAllText(LogsDir, "no es un directorio");
    }

    private void FixLogs() => File.Delete(LogsDir);

    private List<string> Errors => _logger.Entries.Where(e => e.Level == LogLevel.Error).Select(e => e.Message).ToList();

    private List<string> Warnings => _logger.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();

    [Fact]
    public void A_failed_write_does_not_throw_and_leaves_exactly_one_error()
    {
        BreakLogs();

        _log.Record(AuditActor.Ui(),"pipeline.save", AuditOutcome.Ok, "p1", null, null, "guardado");

        var error = Assert.Single(Errors);
        Assert.Contains(FailureText, error);
        Assert.Contains(LogsDir, error);
        Assert.Contains("1 entrada(s) perdida(s)", error);
        Assert.Empty(Warnings);
    }

    [Fact]
    public void Failures_within_five_minutes_warn_once_and_the_next_one_says_how_many_were_lost()
    {
        BreakLogs();

        _log.LogSystem("job.failed", "primera");
        _time.Advance(TimeSpan.FromMinutes(1));
        _log.LogSystem("job.failed", "segunda");
        _time.Advance(TimeSpan.FromMinutes(2));
        _log.LogSystem("scheduler.error", "tercera");
        _time.Advance(TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1));
        _log.LogSystem("job.failed", "cuarta");
        Assert.Single(Errors);

        _time.Advance(TimeSpan.FromSeconds(1));
        _log.LogSystem("job.failed", "quinta");

        Assert.Equal(2, Errors.Count);
        Assert.Contains("1 entrada(s) perdida(s)", Errors[0]);
        // Las tres silenciadas y la que acaba de fallar.
        Assert.Contains("4 entrada(s) perdida(s)", Errors[1]);
    }

    [Fact]
    public void After_recovering_a_new_failure_warns_at_once()
    {
        BreakLogs();
        _log.LogSystem("job.failed", "primera");
        _time.Advance(TimeSpan.FromMinutes(1));
        _log.LogSystem("job.failed", "silenciada");
        Assert.Single(Errors);

        FixLogs();
        _time.Advance(TimeSpan.FromMinutes(1));
        _log.LogSystem("job.done", "ya escribe");

        // La recuperación cuenta las que no llegaron a avisarse.
        var recovered = Assert.Single(Warnings);
        Assert.Contains("1 entrada(s) perdida(s)", recovered);
        Assert.Contains(_log.Query(new ActivityLogFilter()), e => e.Message == "ya escribe");

        BreakLogs();
        _time.Advance(TimeSpan.FromMinutes(1));
        _log.LogSystem("job.failed", "otra vez");

        Assert.Equal(2, Errors.Count);
        Assert.Contains("1 entrada(s) perdida(s)", Errors[1]);
    }

    // El reintento ante un bloqueo transitorio esperaba DENTRO del lock de escritura: mientras
    // dormía, ninguna otra escritura del proceso avanzaba.
    [Fact]
    public async Task The_retry_wait_does_not_hold_back_another_write()
    {
        using var parked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var waits = 0;
        var log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }), _time, _logger)
        {
            RetryWait = () =>
            {
                if (Interlocked.Increment(ref waits) == 1)
                {
                    parked.Set();
                    release.Wait(TimeSpan.FromSeconds(30));
                }
            },
        };

        log.LogSystem("first", "crea el archivo del día");
        var file = Assert.Single(Directory.GetFiles(LogsDir));

        Task writerA;
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            writerA = Task.Run(() => log.LogSystem("a", "A"));
            Assert.True(parked.Wait(TimeSpan.FromSeconds(10)), "A no llegó a reintentar");
        }

        // El archivo ya está libre y A sigue esperando para reintentar: B no debe quedarse detrás.
        var writerB = Task.Run(() => log.LogSystem("b", "B"));
        bool bFinished;
        try
        {
            bFinished = writerB.Wait(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
        }

        await writerA;
        await writerB;
        Assert.True(bFinished, "B esperó a que A terminara de reintentar");
        Assert.Equal(["A", "B"], log.Query(new ActivityLogFilter()).Select(e => e.Message).Where(m => m is "A" or "B").Order());
        Assert.Empty(Errors);
    }

    // El logger es opcional en el constructor: el ActivityLogStore que monta la app (DI) lo recibe.
    [Fact]
    public void The_store_built_by_the_app_logs_its_write_failures()
    {
        using var factory = new BrokenLogsFactory();
        var audit = factory.Services.GetRequiredService<IAuditLog>();

        audit.Record(AuditActor.Ui(), "pipeline.save", AuditOutcome.Ok, "p1", null, null, "guardado");

        Assert.Contains(factory.Logs.Messages, m => m.Contains(FailureText));
    }

    private sealed class BrokenLogsFactory : ApiWebApplicationFactory
    {
        private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-actlog-fail-app", Guid.NewGuid().ToString("N"));

        public BrokenLogsFactory()
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(Path.Combine(_dataDir, "logs"), "no es un directorio");
        }

        public CapturingLoggerProvider Logs { get; } = new();

        protected override IReadOnlyDictionary<string, string?> Settings =>
            new Dictionary<string, string?>(base.Settings) { ["DATA_DIR"] = _dataDir };

        protected override void ConfigureTestServices(IServiceCollection services) =>
            services.AddSingleton<ILoggerProvider>(Logs);
    }

    private sealed class ListLogger : ILogger<ActivityLogStore>
    {
        private readonly object _gate = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public List<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
