using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// F7: el disco de DATA_DIR está bajo si queda menos del 10 % del volumen o menos de 10 GB, el menor de
// los dos umbrales; si no se puede medir, el estado es desconocido (ni bajo ni alerta).
public sealed class DiskSpaceTests
{
    private const long Gb = DiskSpace.Gigabyte;

    // En 2 TB el 10 % serían 200 GB: manda el umbral de 10 GB.
    [Fact]
    public void Volumen_grande_usa_el_umbral_de_10_GB()
    {
        Assert.Equal(10 * Gb, new DiskSpace(0, 2048 * Gb).LowThresholdBytes);
        Assert.True(new DiskSpace(9 * Gb, 2048 * Gb).IsLow);
        Assert.False(new DiskSpace(11 * Gb, 2048 * Gb).IsLow);
    }

    // En 50 GB el 10 % son 5 GB: con 6 GB libres no está bajo aunque sea menos de 10 GB.
    [Fact]
    public void Volumen_pequeno_usa_el_umbral_del_10_por_ciento()
    {
        Assert.Equal(5 * Gb, new DiskSpace(0, 50 * Gb).LowThresholdBytes);
        Assert.True(new DiskSpace(4 * Gb, 50 * Gb).IsLow);
        Assert.False(new DiskSpace(6 * Gb, 50 * Gb).IsLow);
    }

    [Fact]
    public void Justo_en_el_limite_no_esta_bajo()
    {
        Assert.False(new DiskSpace(10 * Gb, 2048 * Gb).IsLow);
        Assert.True(new DiskSpace(10 * Gb - 1, 2048 * Gb).IsLow);
        Assert.False(new DiskSpace(5 * Gb, 50 * Gb).IsLow);
        Assert.True(new DiskSpace(5 * Gb - 1, 50 * Gb).IsLow);
    }

    // Una ruta que no se puede resolver (excepción) o sin unidad que la contenga: desconocido.
    [Fact]
    public void Desconocido_si_no_se_puede_medir()
    {
        Assert.Null(new DriveInfoDiskSpaceProbe().Get("bad\0path"));
        Assert.Null(DriveInfoDiskSpaceProbe.FindMountRoot("/data/sluice", ["/mnt/other"], StringComparison.Ordinal, '/'));
    }

    [Fact]
    public void Disco_real_de_una_ruta_existente_se_mide()
    {
        var space = new DriveInfoDiskSpaceProbe().Get(Path.GetTempPath());

        Assert.NotNull(space);
        Assert.True(space.TotalBytes > 0);
        Assert.InRange(space.FreeBytes, 0, space.TotalBytes);
    }

    // En Windows se mide la propia ruta (GetDiskFreeSpaceEx sigue los puntos de montaje, como el volumen
    // en C:\data de un contenedor): una ruta que no existe no se atribuye a su unidad, es desconocida.
    [Fact]
    public void Windows_ruta_que_no_existe_es_desconocida()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var missing = Path.Combine(Path.GetTempPath(), "sluice-no-existe-" + Guid.NewGuid().ToString("N"));

        Assert.Null(new DriveInfoDiskSpaceProbe().Get(missing));
    }

    // En Linux cada montaje es una "unidad": vale el de prefijo más largo, cortando por separador.
    [Theory]
    [InlineData("/data/sluice/jobs", "/data/sluice")]
    [InlineData("/data/sluice", "/data/sluice")]
    [InlineData("/data/other", "/data")]
    [InlineData("/database/x", "/")]
    public void Linux_elige_el_montaje_de_prefijo_mas_largo(string path, string expected)
    {
        string[] mounts = ["/", "/proc", "/data", "/data/sluice"];

        Assert.Equal(expected, DriveInfoDiskSpaceProbe.FindMountRoot(path, mounts, StringComparison.Ordinal, '/'));
    }

    [Fact]
    public void Windows_compara_la_unidad_sin_distinguir_mayusculas()
    {
        Assert.Equal(@"D:\", DriveInfoDiskSpaceProbe.FindMountRoot(@"d:\sluice\data", [@"C:\", @"D:\"], StringComparison.OrdinalIgnoreCase, '\\'));
    }
}
