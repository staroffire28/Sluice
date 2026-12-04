using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Analytics;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// U4: "Jobs por día" de Analytics y el crecimiento de una tabla agrupan por el día de la zona del
// navegador, no por el día UTC. Se elige una zona cuyo "hoy" no es el de UTC: Kiritimati (UTC+14)
// o Pago Pago (UTC-11); a cualquier hora al menos una de las dos está en otro día.
public sealed class AnalyticsZoneTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-analytics-zone-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Days_are_grouped_in_the_requested_zone()
    {
        var now = DateTimeOffset.UtcNow;
        var utcToday = DateOnly.FromDateTime(now.UtcDateTime);
        var (zone, zoneToday) = new[] { "Pacific/Kiritimati", "Pacific/Pago_Pago" }
            .Select(TimeZoneInfo.FindSystemTimeZoneById)
            .Select(z => (z, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, z).DateTime)))
            .First(z => z.Item2 != utcToday);

        var jobs = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir })));
        jobs.Create(new Job
        {
            Id = "job-zone",
            PipelineId = "pipe-zone",
            Status = JobStatus.Ok,
            StartedAt = now.AddMinutes(-1),
            FinishedAt = now,
            Entities = [new JobEntityResult { Entity = "account", Status = "ok", SqlRows = 10, CsvRows = 4 }],
        });
        var service = new AnalyticsService(jobs, null!, null!);

        var perDay = service.GetSnapshot(zone: zone).JobsPerDay;
        Assert.Equal(zoneToday, perDay[^1].Date);
        Assert.Equal(1, perDay.Single(d => d.Date == zoneToday).Total);

        var growth = service.GetTableGrowth("pipe-zone", "account", zone: zone);
        Assert.Equal(zoneToday, Assert.Single(growth.Growth).Date);
        Assert.Equal(zoneToday, Assert.Single(growth.DailyLoad).Date);
    }
}
