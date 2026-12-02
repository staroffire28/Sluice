using Sluice.Portal.Services;

namespace Sluice.Portal.Tests.Fakes;

// Disco fijado por el test: el espacio real de la máquina no debe decidir si el portal sale degradado
// ni disparar alertas en tests que no las esperan. Por defecto, sobrado (500 GB libres de 1 TB).
internal sealed class FixedDiskSpaceProbe : IDiskSpaceProbe
{
    public static readonly DiskSpace Plenty = new(500 * DiskSpace.Gigabyte, 1024 * DiskSpace.Gigabyte);

    public DiskSpace? Space { get; set; } = Plenty;

    public DiskSpace? Get(string path) => Space;
}
