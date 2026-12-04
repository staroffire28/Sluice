using System.Text.Json;
using Microsoft.Playwright;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.UITests;

// La cronología del job pinta los eventos con clave en el idioma elegido y los antiguos (solo
// texto) tal como se guardaron.
[Collection("blazor-ui")]
public sealed class JobEventsLocalizedTests
{
    private const string JobId = "job-ui-events-localized";

    private readonly BlazorAppFixture _fx;

    public JobEventsLocalizedTests(BlazorAppFixture fx) => _fx = fx;

    [Theory]
    [InlineData("es", "Job cancelado por el usuario.", "SQL MERGE completado (1.234 fila(s)).")]
    [InlineData("en", "Job cancelled by the user.", "SQL MERGE completed (1,234 row(s)).")]
    public async Task Timeline_shows_keyed_events_in_the_chosen_language_and_old_ones_as_stored(string culture, string cancelled, string merged)
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var job = new Job
        {
            Id = JobId,
            PipelineId = BlazorAppFixture.PipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Cancelled,
            StartedAt = at,
            FinishedAt = at.AddMinutes(2),
            Events =
            [
                new JobEvent { At = at, Level = EventLevel.Info, Message = "Evento antiguo sin clave." },
                new JobEvent { At = at.AddMinutes(1), Level = EventLevel.Info, Message = "SQL MERGE completed (1234 row(s)).", MessageKey = "Event.Sql.Completed", MessageArgs = [1234L] },
                new JobEvent { At = at.AddMinutes(2), Level = EventLevel.Warning, Message = "Job cancelado por el usuario.", MessageKey = "Event.Job.CancelledByUser" },
            ],
        };
        var path = Path.Combine(_fx.DataDir, "jobs", JobId + ".json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(job, JsonDefaults.Options));

        try
        {
            var context = await _fx.NewAuthenticatedContextAsync();
            var page = await context.NewPageAsync();
            await page.GotoAsync($"/culture/set?culture={culture}&redirectUri=%2F");
            await page.GotoInteractiveAsync($"/jobs/{JobId}");

            // Los grupos de la cronología pueden salir plegados: se despliega cada uno una vez y se
            // espera a que quede abierto (pulsar antes del repintado lo volvería a plegar).
            await page.GetByTestId("timeline").WaitForAsync(new() { Timeout = 15000 });
            var groups = page.Locator("[data-testid^='timeline-group-']");
            for (var i = 0; i < await groups.CountAsync(); i++)
            {
                var group = groups.Nth(i);
                if (await group.GetAttributeAsync("aria-expanded") == "false")
                {
                    await group.ClickAsync();
                    await Assertions.Expect(group).ToHaveAttributeAsync("aria-expanded", "true");
                }
            }

            var timeline = page.Locator(".jd-event__msg");
            await Assertions.Expect(timeline.Filter(new() { HasText = cancelled })).ToHaveCountAsync(1, new() { Timeout = 15000 });
            await Assertions.Expect(timeline.Filter(new() { HasText = merged })).ToHaveCountAsync(1);
            await Assertions.Expect(timeline.Filter(new() { HasText = "Evento antiguo sin clave." })).ToHaveCountAsync(1);
            await page.AssertNoBlazorErrorsAsync();
        }
        finally
        {
            // El DataDir es de toda la colección: el job sembrado no debe contar en otras páginas.
            File.Delete(path);
        }
    }
}
