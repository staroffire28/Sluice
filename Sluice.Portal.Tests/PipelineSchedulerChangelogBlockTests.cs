using System.Net;
using Sluice.Portal.Models;
using Sluice.Portal.Scheduler;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// F7: un pipeline bloqueado por el changelog es un episodio en su estado. Tras la gracia avisa como
// warning, y de nuevo cada 24 h; al desbloquearse se rearma.
public sealed partial class PipelineSchedulerServiceTests
{
    [Fact]
    public async Task Poll_bloqueo_por_changelog_lo_anota_sin_alertar_durante_la_gracia()
    {
        _pipelines.Add("pipe-cl", enabled: true);
        _catalog.Set("pipe-cl", Catalog(pending: [], blocked: true));

        await PollAsync(CreateService());

        Assert.NotNull(State("pipe-cl").ChangelogBlock);
        Assert.Empty(_webhook.Bodies);
        Assert.DoesNotContain(_activity.Entries, e => e.Action == "changelog.blocked");
        Assert.Empty(_orchestration.Runs);
    }

    [Fact]
    public async Task Poll_bloqueo_por_changelog_tras_la_gracia_avisa_y_repite_cada_24_h()
    {
        _pipelines.Add("pipe-cl", enabled: true);
        _catalog.Set("pipe-cl", Catalog(pending: [], blocked: true));
        SeedChangelogBlock("pipe-cl", seenAgo: PipelineSchedulerService.ChangelogBlockGrace + TimeSpan.FromMinutes(5));
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        Assert.Contains("pipe-cl", Assert.Single(_webhook.Bodies));
        Assert.Equal("warning", Assert.Single(_activity.Entries, e => e.Action == "changelog.blocked").Level);
        Assert.NotNull(State("pipe-cl").ChangelogBlock!.LastAlertedAt);

        SeedChangelogBlock("pipe-cl", seenAgo: TimeSpan.FromHours(30), alertedAgo: TimeSpan.FromHours(25));
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count);
    }

    [Fact]
    public async Task Poll_bloqueo_por_changelog_con_el_webhook_caido_no_cuenta_como_avisado()
    {
        _pipelines.Add("pipe-cl", enabled: true);
        _catalog.Set("pipe-cl", Catalog(pending: [], blocked: true));
        SeedChangelogBlock("pipe-cl", seenAgo: TimeSpan.FromHours(2));
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        Assert.Null(State("pipe-cl").ChangelogBlock!.LastAlertedAt);

        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count);
        Assert.NotNull(State("pipe-cl").ChangelogBlock!.LastAlertedAt);
        Assert.Single(_activity.Entries, e => e.Action == "changelog.blocked");
    }

    [Fact]
    public async Task Poll_changelog_desbloqueado_rearma_el_episodio()
    {
        _pipelines.Add("pipe-cl", enabled: true);
        _catalog.Set("pipe-cl", Catalog(pending: []));
        SeedChangelogBlock("pipe-cl", seenAgo: TimeSpan.FromHours(2), alertedAgo: TimeSpan.FromHours(1));

        await PollAsync(CreateService());

        Assert.Null(State("pipe-cl").ChangelogBlock);
    }

    private void SeedChangelogBlock(string pipelineId, TimeSpan seenAgo, TimeSpan? alertedAgo = null) =>
        new PipelineStateStore(_options).Save(new PipelineState
        {
            PipelineId = pipelineId,
            ChangelogBlock = new ChangelogBlock
            {
                FirstSeenAt = DateTimeOffset.UtcNow - seenAgo,
                LastAlertedAt = alertedAgo is { } ago ? DateTimeOffset.UtcNow - ago : null,
            },
        });
}
