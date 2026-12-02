using System.Net;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// F7: poco espacio en DATA_DIR avisa una vez por episodio con system.alert (deduplicado y reintentado
// como los demás avisos del scheduler), y cada sondeo completado queda anotado para /health.
public sealed partial class PipelineSchedulerServiceTests
{
    private static readonly DiskSpace LowDisk = new(3 * DiskSpace.Gigabyte, 100 * DiskSpace.Gigabyte);

    [Fact]
    public async Task Poll_disco_bajo_alerta_una_vez_y_registra_una_entrada()
    {
        _disk.Space = LowDisk;
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);
        await PollAsync(service);

        var alert = Assert.Single(_webhook.Bodies);
        Assert.Contains("system.alert", alert);
        Assert.Contains("Poco espacio en disco", alert);
        Assert.Equal("warning", Assert.Single(_activity.Entries, e => e.Action == "disk.low").Level);
    }

    [Fact]
    public async Task Poll_disco_bajo_se_rearma_al_recuperarse()
    {
        var service = CreateService();

        _disk.Space = LowDisk;
        await PollAsync(service);
        _disk.Space = Fakes.FixedDiskSpaceProbe.Plenty;
        await PollAsync(service);
        _disk.Space = LowDisk;
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Poco espacio en disco")));
        Assert.Equal(2, _activity.Entries.Count(e => e.Action == "disk.low"));
    }

    [Fact]
    public async Task Poll_disco_bajo_no_entregado_se_reintenta()
    {
        _disk.Space = LowDisk;
        var service = CreateService();

        _webhook.StatusCode = HttpStatusCode.BadRequest;
        await PollAsync(service);
        _webhook.StatusCode = HttpStatusCode.OK;
        await PollAsync(service);
        await PollAsync(service);

        Assert.Equal(2, _webhook.Bodies.Count(b => b.Contains("Poco espacio en disco")));
        Assert.Single(_activity.Entries, e => e.Action == "disk.low");
    }

    // Sin poder medir el disco no se avisa, y tampoco se rearma el episodio en curso.
    [Fact]
    public async Task Poll_disco_desconocido_no_avisa_ni_rearma()
    {
        var service = CreateService();

        _disk.Space = null;
        await PollAsync(service);
        Assert.Empty(_webhook.Bodies);

        _disk.Space = LowDisk;
        await PollAsync(service);
        _disk.Space = null;
        await PollAsync(service);
        _disk.Space = LowDisk;
        await PollAsync(service);

        Assert.Single(_webhook.Bodies);
        Assert.Single(_activity.Entries, e => e.Action == "disk.low");
    }

    [Fact]
    public async Task Poll_anota_el_sondeo_completado()
    {
        Assert.Null(_heartbeat.LastPollAt);

        await PollAsync(CreateService());

        Assert.NotNull(_heartbeat.LastPollAt);
    }

    // Un ciclo que lanza (y que ExecuteAsync captura) también es una vuelta del bucle.
    [Fact]
    public async Task Poll_que_lanza_excepcion_tambien_anota_el_sondeo()
    {
        _pipelines.ThrowOnList = true;

        await Assert.ThrowsAsync<IOException>(() => PollAsync(CreateService()));

        Assert.NotNull(_heartbeat.LastPollAt);
    }
}
