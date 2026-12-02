using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// I5: con la simulación desactivada, la retención de snapshots de origen no puede ser más corta que
// las versiones del parquet: un restore o un reset necesitarían snapshots ya borrados.
public sealed class SettingsRetentionValidationTests
{
    private const string Key = "Page.Settings.Validation.SourceRetentionBelowVersions";

    [Theory]
    [InlineData(5, 7, false, Key)]
    [InlineData(5, 7, true, null)]
    [InlineData(0, 7, false, null)]
    [InlineData(5, 0, false, null)]
    [InlineData(7, 7, false, null)]
    [InlineData(30, 7, false, null)]
    public void Validate_retencion_frente_a_versiones(int retentionDays, int versionDays, bool dryRun, string? expected) =>
        Assert.Equal(expected, SettingsStore.Validate(new AppSettings
        {
            SourceSnapshotRetentionDays = retentionDays,
            ParquetVersionDays = versionDays,
            SourceSnapshotRetentionDryRun = dryRun,
        }));
}
