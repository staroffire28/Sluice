using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// F4: un pipeline, conexión o job con el JSON ilegible salía de los listados con solo un aviso en el
// log. Los almacenes dejan ahora en un registro compartido los ficheros que no pudieron leer, y solo
// cuentan como confirmados cuando llevan así al menos 60 s (un fichero a medio escribir da un error
// pasajero).
public sealed class UnreadableFileRegistryTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-unreadable-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly UnreadableFileRegistry _registry;
    private readonly IOptions<AppOptions> _options;

    public UnreadableFileRegistryTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _registry = new UnreadableFileRegistry(_time);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private PipelineStore Pipelines() => new(_options, unreadable: _registry);

    private ConnectionStore Connections() =>
        new(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider()), unreadable: _registry);

    private JobStore Jobs() => new(_options, unreadable: _registry);

    private string Write(string folder, string name, string content)
    {
        var path = Path.Combine(_dataDir, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private IReadOnlyList<string> ConfirmedPaths() => _registry.Confirmed().Select(f => f.RelativePath).ToList();

    [Fact]
    public void Pipeline_corrupto_se_confirma_tras_60_s_y_otro_listado()
    {
        var store = Pipelines();
        store.Save(new PipelineModel { Id = "ok", Name = "Ok", SourceId = "src", DestinationId = "dst" });
        Write("pipelines", "ventas.json", "{ no es json");

        Assert.Single(store.ListAll());
        Assert.Empty(ConfirmedPaths());

        _time.Advance(TimeSpan.FromSeconds(59));
        store.ListAll();
        Assert.Empty(ConfirmedPaths());

        _time.Advance(TimeSpan.FromSeconds(1));
        store.ListAll();
        var file = Assert.Single(_registry.Confirmed());
        Assert.Equal("pipelines/ventas.json", file.RelativePath);
        Assert.Equal("JsonException", file.Error);
        Assert.True(file.AffectsScheduling);
        Assert.DoesNotContain(_dataDir, file.RelativePath, StringComparison.OrdinalIgnoreCase);
    }

    // Un fichero con el literal JSON null se lee sin error y da "nada": el pipeline o la conexión
    // desaparecía de los listados sin aviso. Cuenta como ilegible, igual que uno corrupto.
    [Theory]
    [InlineData("null")]
    [InlineData("  null\n")]
    public void Fichero_con_el_literal_null_se_trata_como_ilegible(string content)
    {
        var pipelines = Pipelines();
        var connections = Connections();
        pipelines.Save(new PipelineModel { Id = "ok", Name = "Ok", SourceId = "src", DestinationId = "dst" });
        Write("pipelines", "ventas.json", content);
        Write("connections", "origen.json", content);

        Assert.Single(pipelines.ListAll());
        Assert.Empty(connections.ListAll());
        _time.Advance(TimeSpan.FromSeconds(60));
        pipelines.ListAll();
        connections.ListAll();

        Assert.Equal(["connections/origen.json", "pipelines/ventas.json"], ConfirmedPaths().Order());
        Assert.All(_registry.Confirmed(), file => Assert.Equal("JsonException", file.Error));
    }

    [Fact]
    public void Sin_otro_listado_no_se_confirma_aunque_pase_el_tiempo()
    {
        var store = Pipelines();
        Write("pipelines", "ventas.json", "{ no es json");

        store.ListAll();
        _time.Advance(TimeSpan.FromMinutes(5));

        Assert.Empty(ConfirmedPaths());
    }

    [Fact]
    public void Pipeline_reparado_sale_del_registro_en_el_siguiente_listado()
    {
        var store = Pipelines();
        var path = Write("pipelines", "ventas.json", "{ no es json");
        store.ListAll();
        _time.Advance(TimeSpan.FromMinutes(2));
        store.ListAll();
        Assert.Equal(["pipelines/ventas.json"], ConfirmedPaths());

        File.WriteAllText(path, JsonSerializer.Serialize(new PipelineModel { Id = "ventas", Name = "Ventas", SourceId = "src", DestinationId = "dst" }, JsonDefaults.Options));
        store.ListAll();

        Assert.Empty(ConfirmedPaths());
        Assert.Empty(_registry.Confirmed());
    }

    [Fact]
    public void Pipeline_borrado_sale_del_registro_en_el_siguiente_listado()
    {
        var store = Pipelines();
        var path = Write("pipelines", "ventas.json", "{ no es json");
        store.ListAll();
        _time.Advance(TimeSpan.FromMinutes(2));
        store.ListAll();
        Assert.NotEmpty(ConfirmedPaths());

        File.Delete(path);
        store.ListAll();

        Assert.Empty(ConfirmedPaths());
    }

    // Reparado y roto otra vez: vuelve a esperar sus 60 s desde que se vio roto de nuevo.
    [Fact]
    public void Roto_otra_vez_tras_repararlo_vuelve_a_esperar()
    {
        var store = Pipelines();
        var path = Write("pipelines", "ventas.json", "{ no es json");
        store.ListAll();
        _time.Advance(TimeSpan.FromMinutes(2));
        store.ListAll();
        File.WriteAllText(path, JsonSerializer.Serialize(new PipelineModel { Id = "ventas", Name = "Ventas", SourceId = "src", DestinationId = "dst" }, JsonDefaults.Options));
        store.ListAll();

        File.WriteAllText(path, "{ roto otra vez");
        // Recién modificado según el reloj del test (el real va por detrás del avanzado).
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime);
        store.ListAll();

        Assert.Empty(ConfirmedPaths());
    }

    [Fact]
    public void Conexion_corrupta_se_confirma_tras_60_s_y_sale_al_repararla()
    {
        var store = Connections();
        var path = Write("connections", "origen.json", "[ no es una conexión");

        Assert.Empty(store.ListAll());
        Assert.Empty(ConfirmedPaths());

        _time.Advance(TimeSpan.FromSeconds(61));
        store.ListAll();
        var file = Assert.Single(_registry.Confirmed());
        Assert.Equal("connections/origen.json", file.RelativePath);
        Assert.True(file.AffectsScheduling);

        File.Delete(path);
        store.Save(new Connection { Id = "origen", Name = "Origen", Role = ConnectionRole.Source, Type = "adls" });
        Assert.Single(store.ListAll());
        Assert.Empty(ConfirmedPaths());
    }

    // Un fichero que otro proceso tiene abierto en exclusiva un instante (IOException) y que después
    // se lee bien nunca llega a confirmado, aunque su fecha de modificación sea antigua.
    [Fact]
    public void Fichero_bloqueado_un_instante_no_llega_a_confirmado()
    {
        var store = Pipelines();
        store.Save(new PipelineModel { Id = "ventas", Name = "Ventas", SourceId = "src", DestinationId = "dst" });
        var path = Path.Combine(_dataDir, "pipelines", "ventas.json");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Empty(store.ListAll());
            Assert.Empty(ConfirmedPaths());
        }

        _time.Advance(TimeSpan.FromSeconds(90));
        Assert.Single(store.ListAll());
        Assert.Empty(ConfirmedPaths());
    }

    // Un JSON inválido que nadie modifica desde hace al menos 60 s no es una escritura a medias (las
    // escrituras van a un temporal y se renombran): se confirma ya en el primer listado.
    [Fact]
    public void Json_corrupto_sin_modificar_desde_hace_60_s_se_confirma_en_el_primer_listado()
    {
        var path = Write("pipelines", "antiguo.json", "{ no es json");
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddMinutes(-5));

        Pipelines().ListAll();

        Assert.Equal(["pipelines/antiguo.json"], ConfirmedPaths());
    }

    // Una fecha de modificación en el futuro no confirma por sí sola: decide la espera de 60 s.
    [Fact]
    public void Fecha_en_el_futuro_no_confirma_por_la_fecha()
    {
        var path = Write("pipelines", "futuro.json", "{ no es json");
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddDays(1));

        var store = Pipelines();
        store.ListAll();
        Assert.Empty(ConfirmedPaths());

        _time.Advance(TimeSpan.FromSeconds(60));
        store.ListAll();
        Assert.Equal(["pipelines/futuro.json"], ConfirmedPaths());
    }

    // Un job ilegible cuenta en el registro (el Panel lo dice), pero no afecta al scheduler.
    [Fact]
    public void Job_corrupto_se_registra_sin_afectar_al_scheduler()
    {
        var path = Write("jobs", "job-roto.json", "{ no es json");
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddMinutes(-5));
        var store = Jobs();

        store.ListIndex();

        var file = Assert.Single(_registry.Confirmed());
        Assert.Equal("jobs/job-roto.json", file.RelativePath);
        Assert.False(file.AffectsScheduling);

        File.Delete(path);
        store.ListIndex();
        Assert.Empty(_registry.Confirmed());
    }

    // Los jobs se listan por el índice (ListIndex), con su propia lectura: un job con el literal null
    // también cuenta como ilegible, y los jobs válidos siguen en el listado.
    [Fact]
    public void Job_con_el_literal_null_se_registra_como_ilegible()
    {
        var store = Jobs();
        store.Save(new Job { Id = "job-ok", PipelineId = "p1", StartedAt = _time.GetUtcNow() });
        var path = Write("jobs", "job-nulo.json", "null");
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddMinutes(-5));

        Assert.Equal(["job-ok"], store.ListIndex().Select(e => e.Id));

        var file = Assert.Single(_registry.Confirmed());
        Assert.Equal("jobs/job-nulo.json", file.RelativePath);
        Assert.Equal("JsonException", file.Error);
        Assert.False(file.AffectsScheduling);
    }

    // Cada carpeta lleva su propio conjunto: listar las conexiones no borra los pipelines ilegibles.
    [Fact]
    public void Cada_almacen_solo_actualiza_su_carpeta()
    {
        var path = Write("pipelines", "ventas.json", "{ no es json");
        File.SetLastWriteTimeUtc(path, _time.GetUtcNow().UtcDateTime.AddMinutes(-5));
        Pipelines().ListAll();

        Connections().ListAll();
        Jobs().ListIndex();

        Assert.Equal(["pipelines/ventas.json"], ConfirmedPaths());
    }
}
