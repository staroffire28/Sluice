using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

public class SettingsStoreTests : IDisposable
{
    private readonly string _dataDir;

    public SettingsStoreTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-portal-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private SettingsStore CreateStore() =>
        new(Options.Create(new AppOptions { DataDir = _dataDir }));

    // Antes un settings.json ilegible apagaba las alertas sin dejar rastro. Get() está en el hot path:
    // un error por versión del fichero, no por llamada.
    [Fact]
    public void Get_con_archivo_ilegible_lo_loguea_una_vez_por_version_del_fichero()
    {
        var path = Path.Combine(_dataDir, "settings.json");
        File.WriteAllText(path, "{ no es json");
        var logger = new CapturingLogger();
        var store = new SettingsStore(Options.Create(new AppOptions { DataDir = _dataDir }), logger);

        store.Get();
        store.Get();
        Assert.False(store.TryGet(out _));
        Assert.Single(logger.Errors);

        File.WriteAllText(path, "{ sigue roto");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        store.Get();
        Assert.Equal(2, logger.Errors.Count);
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<SettingsStore>
    {
        public List<string> Errors { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Error)
            {
                Errors.Add(formatter(state, exception));
            }
        }
    }

    [Fact]
    public void Get_SinArchivo_DevuelveDefaults()
    {
        var settings = CreateStore().Get();

        Assert.Equal(30, settings.SourceSnapshotRetentionDays);
        Assert.True(settings.SourceSnapshotRetentionDryRun);
        Assert.True(settings.SourceSnapshotRetentionRequireParquet);
        Assert.False(settings.AlertEnabled);
        Assert.Null(settings.AlertWebhookUrl);
    }

    // Un settings.json de antes de «Días sin datos» no trae la clave: el resaltado debe quedar en 7
    // días, no desactivado en silencio (System.Text.Json la dejaría en 0).
    [Fact]
    public void Get_SinClaveStaleTableDays_UsaElDefault()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{\"schedulerPollMinutes\": 5}");

        Assert.Equal(7, CreateStore().Get().StaleTableDays);
    }

    // La retención no debe purgar con los valores por defecto si settings.json existe pero no
    // se puede leer: TryGet distingue "no hay archivo" (defaults, válido) de "ilegible".
    [Fact]
    public void TryGet_SinArchivo_DevuelveTrueConDefaults()
    {
        Assert.True(CreateStore().TryGet(out var settings));
        Assert.Equal(new AppSettings().RetentionDays, settings.RetentionDays);
    }

    [Fact]
    public void TryGet_ArchivoCorrupto_DevuelveFalse()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), "{ corrupto");

        Assert.False(CreateStore().TryGet(out _));
    }

    [Fact]
    public void TryGet_ArchivoValido_DevuelveSusValores()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), """{"retentionDays":365}""");

        Assert.True(CreateStore().TryGet(out var settings));
        Assert.Equal(365, settings.RetentionDays);
    }

    [Fact]
    public void Get_JsonLegacySinRetencion_AplicaDefaultsDeRetencion()
    {
        File.WriteAllText(
            Path.Combine(_dataDir, "settings.json"),
            """{"schedulerPollMinutes":5,"taskLeaseSeconds":120,"reconDivergencePct":1,"retentionDays":90}""");

        var settings = CreateStore().Get();

        Assert.Equal(30, settings.SourceSnapshotRetentionDays);
        Assert.True(settings.SourceSnapshotRetentionDryRun);
        Assert.True(settings.SourceSnapshotRetentionRequireParquet);
    }

    [Fact]
    public void Get_JsonConDryRunExplicitoFalse_NoSobreescribe()
    {
        File.WriteAllText(
            Path.Combine(_dataDir, "settings.json"),
            """
            {
              "schedulerPollMinutes": 5,
              "sourceSnapshotRetentionDays": 30,
              "sourceSnapshotRetentionDryRun": false,
              "sourceSnapshotRetentionRequireParquet": true
            }
            """);

        var settings = CreateStore().Get();

        Assert.False(settings.SourceSnapshotRetentionDryRun);
    }

    [Fact]
    public void Get_JsonLegacySinAlertas_AplicaAlertEnabledFalse()
    {
        File.WriteAllText(
            Path.Combine(_dataDir, "settings.json"),
            """{"schedulerPollMinutes":5,"taskLeaseSeconds":120}""");

        var settings = CreateStore().Get();

        Assert.False(settings.AlertEnabled);
    }

    // Settings sin validar: con TaskLeaseSeconds = 0 los leases nacían vencidos y otra réplica
    // reclamaba tareas en curso; también se aceptaba un webhook http:// o que no era una URL.
    [Theory]
    [InlineData(0, 120, 1.0, null)]
    [InlineData(5, 10, 1.0, null)]
    [InlineData(5, 120, -1.0, null)]
    [InlineData(5, 120, 101.0, null)]
    [InlineData(5, 120, 1.0, "http://logic.example/hook")]
    [InlineData(5, 120, 1.0, "no es una url")]
    public void Save_RechazaValoresFueraDeRango(int poll, int lease, double divergence, string? webhook)
    {
        var store = CreateStore();

        Assert.Throws<InvalidOperationException>(() => store.Save(new AppSettings
        {
            SchedulerPollMinutes = poll,
            TaskLeaseSeconds = lease,
            ReconDivergencePct = divergence,
            AlertWebhookUrl = webhook,
        }));
        Assert.False(File.Exists(Path.Combine(_dataDir, "settings.json"))); // no se guardó nada
    }

    // A1 (3b): la traza de auditoría tiene su propia retención, con un mínimo fijo de 90 días.
    [Theory]
    [InlineData(89, "Page.Settings.Validation.AuditRetentionDays")]
    [InlineData(0, "Page.Settings.Validation.AuditRetentionDays")]
    [InlineData(-1, "Page.Settings.Validation.AuditRetentionDays")]
    [InlineData(90, null)]
    [InlineData(365, null)]
    public void Validate_RetencionDelRegistroDeActividad_MinimoDe90(int days, string? expected)
    {
        Assert.Equal(90, SettingsStore.MinAuditRetentionDays);
        Assert.Equal(expected, SettingsStore.Validate(new AppSettings { AuditRetentionDays = days }));
    }

    [Fact]
    public void Save_RechazaUnaRetencionDelRegistroMenorQue90()
    {
        Assert.Throws<InvalidOperationException>(() => CreateStore().Save(new AppSettings { AuditRetentionDays = 30 }));
        Assert.False(File.Exists(Path.Combine(_dataDir, "settings.json")));
    }

    // Un settings.json de antes del ajuste no trae la clave: 90, no 0 (System.Text.Json la dejaría en 0).
    [Fact]
    public void Get_SinClaveAuditRetentionDays_UsaElDefault()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), """{"schedulerPollMinutes":5,"retentionDays":30}""");

        var settings = CreateStore().Get();

        Assert.Equal(90, settings.AuditRetentionDays);
        Assert.Equal(30, settings.RetentionDays);
        Assert.Null(SettingsStore.Validate(settings));
    }

    [Fact]
    public void Get_ConAuditRetentionDays_RespetaElValorGuardado()
    {
        File.WriteAllText(Path.Combine(_dataDir, "settings.json"), """{"auditRetentionDays":400}""");

        Assert.Equal(400, CreateStore().Get().AuditRetentionDays);
    }

    [Fact]
    public void Validate_AceptaLosValoresPorDefectoYUnWebhookHttps()
    {
        Assert.Null(SettingsStore.Validate(new AppSettings()));
        Assert.Null(SettingsStore.Validate(new AppSettings { AlertWebhookUrl = "https://logic.example/hook?sig=x" }));
    }
}