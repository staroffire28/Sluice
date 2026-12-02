using System.Net;

namespace Sluice.Portal.Tests;

// El fallo del scheduler en un pipeline es un episodio: se registra y alerta una vez, y se rearma
// cuando ese pipeline vuelve a evaluarse sin error. La cancelación del apagado no es un fallo.
public sealed partial class PipelineSchedulerServiceTests
{
    [Fact]
    public async Task Poll_fallo_repetido_en_un_pipeline_avisa_una_vez_y_se_rearma_al_recuperarse()
    {
        _pipelines.Add("pipe-bad", enabled: true);
        _catalog.Set("pipe-bad", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _orchestration.FailFor = "pipe-bad";
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);
        await PollAsync(service);

        Assert.Single(_activity.Entries, e => e.Action == "scheduler.error");
        Assert.Single(_webhook.Bodies, b => b.Contains("Scheduler failed for pipe-bad"));

        _orchestration.FailFor = null;
        await PollAsync(service);
        _orchestration.FailFor = "pipe-bad";
        await PollAsync(service);

        Assert.Equal(2, _activity.Entries.Count(e => e.Action == "scheduler.error"));
        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Scheduler failed for pipe-bad")));
    }

    [Fact]
    public async Task Poll_alerta_de_fallo_no_entregada_se_reintenta_sin_repetir_el_registro()
    {
        _pipelines.Add("pipe-bad", enabled: true);
        _catalog.Set("pipe-bad", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        _orchestration.FailFor = "pipe-bad";
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Scheduler failed for pipe-bad")));
        Assert.Single(_activity.Entries, e => e.Action == "scheduler.error");
    }

    [Fact]
    public async Task Poll_cancelado_por_el_apagado_no_cuenta_como_fallo_del_pipeline()
    {
        _pipelines.Add("pipe-1", enabled: true);
        _catalog.Set("pipe-1", Catalog(pending: ["2026-06-01T08.00.00Z"]));
        using var shutdown = new CancellationTokenSource();
        _orchestration.OnRun = _ =>
        {
            shutdown.Cancel();
            shutdown.Token.ThrowIfCancellationRequested();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService().PollAsync(shutdown.Token));

        Assert.DoesNotContain(_activity.Entries, e => e.Action == "scheduler.error");
        Assert.Empty(_webhook.Bodies);
    }
}
