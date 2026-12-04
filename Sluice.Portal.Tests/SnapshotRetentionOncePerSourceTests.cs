using Microsoft.Extensions.Logging.Abstractions;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// Con varios pipelines en una fuente, el barrido la trata una sola vez: la simulación no multiplica
// el recuento de carpetas elegibles.
public sealed partial class SnapshotRetentionSharedSourceTests
{
    [Fact]
    public async Task VariosPipelinesEnUnaFuente_SeBarreUnaVez()
    {
        var adls = new RecordingAdlsClient(Snapshots, "2026-06-24T08.00.00Z");
        var service = new SnapshotRetentionService(
            new PipelinesWithState([("pipe-a", "src-1", Newest), ("pipe-b", "src-1", Newest)]),
            new RunningJobs(null),
            new SingleAdlsClientFactory(adls, null),
            new RecordingActivityLog(),
            NullLogger<SnapshotRetentionService>.Instance);

        var result = await service.SweepAsync(
            Now,
            new AppSettings
            {
                SourceSnapshotRetentionDays = 7,
                SourceSnapshotRetentionDryRun = true,
                SourceSnapshotRetentionRequireParquet = false,
            });

        // Procesados 24, piso 14: 10 elegibles, una sola vez.
        Assert.Equal(10, result.WouldDelete);
    }
}
