using System.Globalization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// Entradas del activity log como (clave, args): se pintan en el idioma de quien las ve, la búsqueda
// encuentra también por ese texto, y las entradas sin clave se leen como siempre.
public sealed class ActivityLogLocalizedTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-actloc-" + Guid.NewGuid().ToString("N"));

    private static readonly IStringLocalizer L = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance)
        .Create(typeof(SharedResource));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private static T In<T>(string culture, Func<T> run)
    {
        var (previous, previousUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return run();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (previous, previousUi);
        }
    }

    // AuditAsync guarda el resultado y el fallo con su clave: el fallo como "{fallo}: {excepción}",
    // con el fallo traducido y la excepción tal cual.
    [Fact]
    public async Task Audited_results_and_failures_render_in_the_viewer_language()
    {
        var log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        await log.AuditAsync(AuditActor.Ui(), "pipeline.create", "pipe-a", () => Task.FromResult("Ventas"),
            name => new AuditResult($"Pipeline {name} creado.", MessageKey: "Activity.Pipeline.Created", MessageArgs: [name]),
            "No se pudo crear el pipeline Ventas", failureKey: "Activity.Failed.PipelineCreate", failureArgs: ["Ventas"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => log.AuditAsync<string>(AuditActor.Ui(), "pipeline.create", "pipe-b",
            () => throw new InvalidOperationException("nombre repetido"),
            name => new AuditResult(name),
            "No se pudo crear el pipeline Compras", failureKey: "Activity.Failed.PipelineCreate", failureArgs: ["Compras"]));

        var all = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir })).Query(new ActivityLogFilter());

        Assert.Equal("Pipeline Ventas created.", In("en", () => EventText.Render(L, all.Single(e => e.PipelineId == "pipe-a"))));
        Assert.Equal("Could not create pipeline Compras: nombre repetido", In("en", () => EventText.Render(L, all.Single(e => e.PipelineId == "pipe-b"))));
        Assert.Equal("No se pudo crear el pipeline Compras: nombre repetido", all.Single(e => e.PipelineId == "pipe-b").Message);
    }

    [Fact]
    public void Keyed_entries_render_and_are_found_by_their_translated_text()
    {
        var log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        log.LogSystem("retention.error", "El barrido de retención falló: disco lleno", null, null, "error", "Activity.Retention.Error", "disco lleno");
        log.Record(AuditActor.Ui("10.0.0.1"), "auth.logout", AuditOutcome.Ok, null, null, null, "Cierre de sesión.", null, "Activity.Logout.Ok");
        log.LogSystem("legacy", "entrada antigua sin clave");

        var reader = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        var all = reader.Query(new ActivityLogFilter());
        Assert.Equal("The retention sweep failed: disco lleno", In("en", () => EventText.Render(L, all.Single(e => e.Action == "retention.error"))));
        Assert.Equal("Signed out.", In("en", () => EventText.Render(L, all.Single(e => e.Action == "auth.logout"))));
        Assert.Equal("entrada antigua sin clave", In("en", () => EventText.Render(L, all.Single(e => e.Action == "legacy"))));

        // En inglés se encuentra por el texto inglés; por el guardado (español), también.
        var byEnglish = In("en", () => reader.Query(new ActivityLogFilter(Search: "Signed out", Text: e => EventText.Render(L, e))));
        var byStored = In("en", () => reader.Query(new ActivityLogFilter(Search: "Cierre de sesión", Text: e => EventText.Render(L, e))));
        var withoutText = reader.Query(new ActivityLogFilter(Search: "Signed out"));
        Assert.Equal("auth.logout", Assert.Single(byEnglish).Action);
        Assert.Equal("auth.logout", Assert.Single(byStored).Action);
        Assert.Empty(withoutText);
    }
}
