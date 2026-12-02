using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// U1: el filtro Desde/Hasta de Jobs y su CSV toman el día y la hora en la zona del navegador,
// como Logs. Un job de las 20:00 UTC del 8 es del día 9 en Tokio (UTC+9).
public sealed class JobsExportZoneTests : IClassFixture<ApiWebApplicationFactory>, IDisposable
{
    private readonly ApiWebApplicationFactory _factory;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-jobszone-" + Guid.NewGuid().ToString("N"));

    public JobsExportZoneTests(ApiWebApplicationFactory factory) => _factory = factory;

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Date_range_takes_the_day_in_its_zone()
    {
        var jobs = new JobService(new JobStore(Options.Create(new AppOptions { DataDir = _dataDir })));
        Create(jobs, "job-zone", "pipe-zone", "2026-10-08T20:00:00Z");
        var day9 = new DateOnly(2026, 10, 9);

        Assert.Equal(1, jobs.Count(range: new DateRange(day9, day9, TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo"))));
        Assert.Equal(0, jobs.Count(range: new DateRange(day9, day9, TimeZoneInfo.Utc)));
    }

    [Fact]
    public async Task Jobs_export_filters_days_and_writes_times_in_the_requested_zone()
    {
        Create(_factory.Services.GetRequiredService<IJobService>(), "job-exp-zone", "pipe-export-zone", "2026-10-08T20:00:00Z");
        var client = _factory.CreateAuthenticatedClient();

        var inTokyo = await ReadCsvAsync(await client.GetAsync("/api/jobs/export?pipelineId=pipe-export-zone&from=2026-10-09&to=2026-10-09&tz=Asia%2FTokyo"));
        var inUtc = await ReadCsvAsync(await client.GetAsync("/api/jobs/export?pipelineId=pipe-export-zone&from=2026-10-09&to=2026-10-09&tz=UTC"));

        Assert.Equal(2, inTokyo.Length);
        Assert.Contains(",2026-10-09 05:00:00,", inTokyo[1]);
        Assert.Single(inUtc);
    }

    private static async Task<string[]> ReadCsvAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync();
        return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3)
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
    }

    private static void Create(IJobService jobs, string id, string pipelineId, string startedAt) =>
        jobs.Create(new Job
        {
            Id = id,
            PipelineId = pipelineId,
            Type = JobType.Incremental,
            Status = JobStatus.Ok,
            StartedAt = DateTimeOffset.Parse(startedAt, System.Globalization.CultureInfo.InvariantCulture),
        });
}
