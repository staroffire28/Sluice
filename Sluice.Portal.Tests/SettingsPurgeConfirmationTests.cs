using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// U4: Ajustes pide confirmación solo cuando el guardado hace que la retención de snapshots del origen
// pase a borrar de verdad (antes no borraba y ahora sí: días > 0 y simulación desactivada).
public class SettingsPurgeConfirmationTests
{
    [Theory]
    // Desactivar la simulación con la retención activa.
    [InlineData(30, true, 30, false, true)]
    // Activar la retención con la simulación ya desactivada (desde 0 o negativo).
    [InlineData(0, false, 30, false, true)]
    [InlineData(-1, false, 30, false, true)]
    // Las dos cosas a la vez.
    [InlineData(0, true, 30, false, true)]
    // Ya borraba de verdad: cambiar los días no vuelve a pedirlo.
    [InlineData(30, false, 30, false, false)]
    [InlineData(30, false, 60, false, false)]
    // Volver a la simulación o desactivar la retención no borra.
    [InlineData(30, false, 30, true, false)]
    [InlineData(30, false, 0, false, false)]
    // Desactivar la simulación sin retención (0 o negativo) no borra.
    [InlineData(30, true, 0, false, false)]
    [InlineData(0, true, -5, false, false)]
    // Sin tocar nada de la retención.
    [InlineData(30, true, 30, true, false)]
    [InlineData(30, true, 60, true, false)]
    [InlineData(0, false, 0, false, false)]
    public void Pide_confirmacion_solo_si_pasa_a_borrar_de_verdad(
        int savedDays, bool savedDryRun, int nextDays, bool nextDryRun, bool expected)
    {
        var saved = new AppSettings { SourceSnapshotRetentionDays = savedDays, SourceSnapshotRetentionDryRun = savedDryRun };
        var next = new AppSettings { SourceSnapshotRetentionDays = nextDays, SourceSnapshotRetentionDryRun = nextDryRun };

        Assert.Equal(expected, SettingsStore.StartsDeletingSourceSnapshots(saved, next));
    }

    // Otros campos no cuentan: con la purga igual antes y después, cambiar el resto no lo pide.
    [Fact]
    public void Cambiar_otros_ajustes_no_pide_confirmacion()
    {
        var saved = new AppSettings { SourceSnapshotRetentionDays = 30, SourceSnapshotRetentionDryRun = true };
        var next = saved with { StaleTableDays = 3, RetentionDays = 10, SourceSnapshotRetentionRequireParquet = false };

        Assert.False(SettingsStore.StartsDeletingSourceSnapshots(saved, next));
    }
}
