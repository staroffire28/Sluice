using Sluice.Portal.Components.Shared;

namespace Sluice.Portal.Tests;

// F7: la píldora de salud lee el status del cuerpo de /health. Consulta /health desde el servidor (no
// desde el navegador), así que se cubre aquí su lectura del cuerpo: con "degraded" pasa a "Degradado"
// con el motivo en el title; con "ok" (o un cuerpo que no entiende) sigue "En línea".
public sealed class HealthPillReasonsTests
{
    [Theory]
    [InlineData("""{"status":"ok","scheduler":"ok","disk":"ok"}""")]
    [InlineData("""{"status":"ok","scheduler":"ok","disk":"unknown"}""")]
    [InlineData("""{"status":"ok"}""")]
    [InlineData("no es json")]
    public void Sin_degradar_no_hay_motivos(string body)
    {
        Assert.Null(HealthPill.DegradedReasons(body));
    }

    [Fact]
    public void Scheduler_parado()
    {
        Assert.Equal(
            ["Common.Health.Reason.SchedulerStale"],
            HealthPill.DegradedReasons("""{"status":"degraded","scheduler":"stale","disk":"ok"}"""));
    }

    [Fact]
    public void Disco_bajo()
    {
        Assert.Equal(
            ["Common.Health.Reason.DiskLow"],
            HealthPill.DegradedReasons("""{"status":"degraded","scheduler":"ok","disk":"low"}"""));
    }

    [Fact]
    public void Los_dos_motivos()
    {
        Assert.Equal(
            ["Common.Health.Reason.SchedulerStale", "Common.Health.Reason.DiskLow"],
            HealthPill.DegradedReasons("""{"status":"degraded","scheduler":"stale","disk":"low"}"""));
    }
}
