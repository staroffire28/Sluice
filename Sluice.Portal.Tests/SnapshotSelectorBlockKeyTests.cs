using Sluice.Portal.Services.Adls;

namespace Sluice.Portal.Tests;

// U4: el motivo de bloqueo del ingest viaja como clave con argumentos, para pintarlo en el idioma
// del usuario en el evento del job y en Snapshots; BlockReason sigue en inglés para los logs.
public sealed class SnapshotSelectorBlockKeyTests
{
    [Fact]
    public void Missing_changelog_has_a_key()
    {
        var result = SnapshotSelector.Select(["2026-01-01T00.00.00Z"], null, null);

        Assert.True(result.Blocked);
        Assert.Equal("Event.Ingest.ChangelogMissing", result.BlockReasonKey);
        Assert.Empty(result.BlockReasonArgs!);
        Assert.NotNull(result.BlockReason);
    }

    [Fact]
    public void Changelog_folder_not_listed_has_a_key_with_the_folder()
    {
        var result = SnapshotSelector.Select(["2026-01-01T00.00.00Z"], null, "2026-01-02T00.00.00Z");

        Assert.True(result.Blocked);
        Assert.Equal("Event.Ingest.ChangelogFolderMissing", result.BlockReasonKey);
        Assert.Equal(["2026-01-02T00.00.00Z"], result.BlockReasonArgs!);
    }

    [Fact]
    public void Not_blocked_has_no_key()
    {
        var result = SnapshotSelector.Select(["2026-01-01T00.00.00Z", "2026-01-02T00.00.00Z"], null, "2026-01-02T00.00.00Z");

        Assert.False(result.Blocked);
        Assert.Null(result.BlockReasonKey);
    }
}
