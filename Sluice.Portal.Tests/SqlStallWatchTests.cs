using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Services.Pipeline;

namespace Sluice.Portal.Tests;

// Aviso de posible bloqueo en la etapa SQL: las sentencias corren sin límite de tiempo, así que si
// la etapa pasa más del umbral sin avanzar se avisa (una vez por tramo). El reloj es falso: el
// aviso depende del tiempo simulado, no de esperas reales (con Task.Delay el test era intermitente).
public sealed class SqlStallWatchTests
{
    // Umbral de 20 min: el vigilante mira cada 5 min (un cuarto del umbral).
    private static readonly TimeSpan Threshold = TimeSpan.FromMinutes(20);

    [Fact]
    public void Warns_once_when_a_step_exceeds_the_threshold()
    {
        var time = new FakeTimeProvider();
        var stalls = new List<(string Step, TimeSpan Elapsed)>();
        using var watch = new SqlStallWatch(Threshold, (step, elapsed) => stalls.Add((step, elapsed)), NullLogger.Instance, time);

        watch.Touch("account · orphans");
        time.Advance(Threshold - TimeSpan.FromMinutes(1));
        Assert.Empty(stalls);

        time.Advance(TimeSpan.FromMinutes(1));
        time.Advance(Threshold * 2);

        var stall = Assert.Single(stalls);
        Assert.Equal("account · orphans", stall.Step);
        Assert.Equal(Threshold, stall.Elapsed);
    }

    [Fact]
    public void A_step_that_keeps_advancing_does_not_warn()
    {
        var time = new FakeTimeProvider();
        var stalls = 0;
        using var watch = new SqlStallWatch(Threshold, (_, _) => stalls++, NullLogger.Instance, time);

        for (var i = 0; i < 12; i++)
        {
            watch.Touch($"account · merge {i}");
            time.Advance(Threshold / 2);
        }

        Assert.Equal(0, stalls);
    }

    // Tras un aviso, avanzar a otro tramo vuelve a armarlo: un segundo atasco también se avisa.
    [Fact]
    public void Advancing_after_a_warning_rearms_it()
    {
        var time = new FakeTimeProvider();
        var stalls = new List<(string Step, TimeSpan Elapsed)>();
        using var watch = new SqlStallWatch(Threshold, (step, elapsed) => stalls.Add((step, elapsed)), NullLogger.Instance, time);

        watch.Touch("account · merge");
        time.Advance(Threshold);
        watch.Touch("account · count");
        time.Advance(Threshold);

        Assert.Equal(["account · merge", "account · count"], stalls.Select(s => s.Step));
    }

    // Avisar escribe en el job (lock con timeout, IO): si lanza, el vigilante lo registra y sigue. Una
    // excepción sin capturar en el callback del Timer terminaba el proceso del worker en pleno MERGE.
    [Fact]
    public void A_warning_that_throws_does_not_stop_the_watch()
    {
        var time = new FakeTimeProvider();
        var stalls = new List<(string Step, TimeSpan Elapsed)>();
        using var watch = new SqlStallWatch(Threshold, (step, elapsed) =>
        {
            stalls.Add((step, elapsed));
            if (step == "account · merge")
            {
                throw new TimeoutException("El job está bloqueado por otro proceso.");
            }
        }, NullLogger.Instance, time);

        watch.Touch("account · merge");
        time.Advance(Threshold);
        watch.Touch("account · count");
        time.Advance(Threshold);

        Assert.Equal(["account · merge", "account · count"], stalls.Select(s => s.Step));
    }
}
