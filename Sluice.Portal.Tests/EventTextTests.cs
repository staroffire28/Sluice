using System.Globalization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// Eventos del job como (clave, args): se pintan en el idioma de quien los ve y, sin clave o si la
// clave no encaja, con el texto guardado. Los job.json de antes se siguen leyendo igual.
public sealed class EventTextTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-eventtext-" + Guid.NewGuid().ToString("N"));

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

    private static string In(string culture, Func<string> render)
    {
        var (previous, previousUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return render();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (previous, previousUi);
        }
    }

    [Fact]
    public void A_keyed_event_renders_in_the_viewer_language_with_culture_numbers()
    {
        var e = new JobEvent { Message = "SQL MERGE completed (1234567 row(s)).", MessageKey = "Event.Sql.Completed", MessageArgs = [1234567L] };

        Assert.Equal("SQL MERGE completed (1,234,567 row(s)).", In("en", () => EventText.Render(L, e)));
        Assert.Equal("SQL MERGE completado (1.234.567 fila(s)).", In("es", () => EventText.Render(L, e)));
    }

    [Theory]
    [InlineData(null)]                     // evento anterior a la clave
    [InlineData("Event.DoesNotExist")]     // clave que este portal no conoce (worker más nuevo)
    public void Without_a_known_key_the_stored_text_is_shown(string? key)
    {
        var e = new JobEvent { Message = "texto guardado", MessageKey = key, MessageArgs = [1] };

        Assert.Equal("texto guardado", In("en", () => EventText.Render(L, e)));
    }

    [Fact]
    public void Args_that_do_not_fit_the_template_fall_back_to_the_stored_text()
    {
        var e = new JobEvent { Message = "texto guardado", MessageKey = "Event.Diff.Completed", MessageArgs = [3] };

        Assert.Equal("texto guardado", In("en", () => EventText.Render(L, e)));
    }

    // Un texto compuesto (cierre del ingest con sus partes opcionales) se pinta parte a parte, también
    // tras pasar por job.json; si una parte no se puede pintar, se muestra el texto guardado entero.
    [Fact]
    public void Composite_texts_render_each_part_and_survive_job_json()
    {
        var store = new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        var jobs = new JobService(store);
        jobs.Create(new Job { Id = "job-parts", PipelineId = "pipe-evt" });
        jobs.AppendEvent("job-parts", EventLevel.Warning, "texto guardado", null, "Event.Ingest.CompletionWithParts",
            new EventPart("Event.Ingest.Completed", 3, 2), new EventPart("Event.Ingest.Part.Failed", 1, "contact"), "", "");
        jobs.AppendEvent("job-parts", EventLevel.Warning, "texto guardado", null, "Event.Ingest.CompletionWithParts",
            new EventPart("Event.DoesNotExist"), "", "", "");

        var events = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }))).Get("job-parts")!.Events;

        Assert.Equal("Ingest completed: 3 snapshot(s), 2 entity(ies). 1 entity(ies) failed: contact.", In("en", () => EventText.Render(L, events[0])));
        Assert.Equal("Ingesta completada: 3 snapshot(s), 2 entidad(es). 1 entidad(es) fallaron: contact.", In("es", () => EventText.Render(L, events[0])));
        Assert.Equal("texto guardado", In("en", () => EventText.Render(L, events[1])));
    }

    [Fact]
    public void Key_and_args_survive_job_json_and_old_files_still_read()
    {
        var store = new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }));
        var jobs = new JobService(store);
        jobs.Create(new Job { Id = "job-evt", PipelineId = "pipe-evt" });

        jobs.AppendEvent("job-evt", EventLevel.Info, "Reconcile completed. Max divergence: 12.50%.", null, "Event.Reconcile.Completed", 12.5);
        jobs.AppendEvent("job-evt", EventLevel.Warning, "solo texto");

        var events = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }))).Get("job-evt")!.Events;
        Assert.Equal("Reconcile completed. Max divergence: 12.50%.", In("en", () => EventText.Render(L, events[0])));
        Assert.Equal("Conciliación completada. Divergencia máxima: 12,50 %.", In("es", () => EventText.Render(L, events[0])));
        Assert.Null(events[1].MessageKey);
        Assert.Equal("solo texto", In("en", () => EventText.Render(L, events[1])));

        // Un evento sin clave no escribe los campos nuevos: el job.json queda como antes.
        var json = File.ReadAllText(Directory.GetFiles(_dataDir, "job-evt.json", SearchOption.AllDirectories).Single());
        Assert.Equal(1, json.Split("messageKey").Length - 1);
    }
}
