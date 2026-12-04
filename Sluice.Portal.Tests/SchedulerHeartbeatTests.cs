using Microsoft.Extensions.Time.Testing;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// F7: el scheduler se da por parado si lleva más de tres intervalos de sondeo sin completar ninguno,
// con un mínimo de 15 min; antes del primer sondeo el margen cuenta desde el arranque.
public sealed class SchedulerHeartbeatTests
{
    private readonly FakeTimeProvider _time = new();

    [Fact]
    public void Dentro_del_margen_no_esta_parado()
    {
        var heartbeat = new SchedulerHeartbeat(_time);
        heartbeat.MarkPollCompleted();

        _time.Advance(TimeSpan.FromMinutes(14));

        Assert.False(heartbeat.IsStale(savedPollMinutes: 5));
    }

    [Fact]
    public void Fuera_del_margen_esta_parado_y_un_sondeo_nuevo_lo_rearma()
    {
        var heartbeat = new SchedulerHeartbeat(_time);
        heartbeat.MarkPollCompleted();

        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 5));

        heartbeat.MarkPollCompleted();
        Assert.False(heartbeat.IsStale(savedPollMinutes: 5));
        Assert.Equal(_time.GetUtcNow(), heartbeat.LastPollAt);
    }

    [Fact]
    public void Antes_del_primer_sondeo_cuenta_desde_el_arranque()
    {
        var heartbeat = new SchedulerHeartbeat(_time);

        _time.Advance(TimeSpan.FromMinutes(14));
        Assert.Null(heartbeat.LastPollAt);
        Assert.False(heartbeat.IsStale(savedPollMinutes: 5));

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 5));
    }

    // Con un intervalo largo manda el triple del intervalo (10 min → 30 min).
    [Fact]
    public void Intervalo_grande_usa_tres_intervalos()
    {
        var heartbeat = new SchedulerHeartbeat(_time);
        heartbeat.MarkPollCompleted();

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.False(heartbeat.IsStale(savedPollMinutes: 10));

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 10));
        Assert.Equal(TimeSpan.FromMinutes(30), SchedulerHeartbeat.StaleAfter(10));
    }

    // Con un intervalo corto manda el mínimo de 15 min (1 min → 15 min, no 3).
    [Fact]
    public void Intervalo_pequeno_usa_el_minimo_de_15_min()
    {
        var heartbeat = new SchedulerHeartbeat(_time);
        heartbeat.MarkPollCompleted();

        _time.Advance(TimeSpan.FromMinutes(4));
        Assert.False(heartbeat.IsStale(savedPollMinutes: 1));

        _time.Advance(TimeSpan.FromMinutes(12));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 1));
        Assert.Equal(TimeSpan.FromMinutes(15), SchedulerHeartbeat.StaleAfter(1));
    }

    // Si se baja el intervalo en Ajustes con una espera en curso, el margen sigue cubriendo esa espera
    // (el scheduler anota el intervalo por el que está esperando).
    [Fact]
    public void Bajar_el_intervalo_con_una_espera_en_curso_no_lo_da_por_parado()
    {
        var heartbeat = new SchedulerHeartbeat(_time);
        heartbeat.MarkPollCompleted();
        heartbeat.MarkWaiting(60);

        _time.Advance(TimeSpan.FromMinutes(20));
        Assert.False(heartbeat.IsStale(savedPollMinutes: 5));
        Assert.Equal(TimeSpan.FromMinutes(180), heartbeat.CurrentStaleAfter(5));

        _time.Advance(TimeSpan.FromMinutes(161));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 5));

        // La espera siguiente ya usa el intervalo nuevo.
        heartbeat.MarkPollCompleted();
        heartbeat.MarkWaiting(5);
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.True(heartbeat.IsStale(savedPollMinutes: 5));
    }
}
