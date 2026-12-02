using Sluice.Portal.Services.Adls;

namespace Sluice.Portal.Tests;

// OpenParquetReadAsync copiaba el parquet entero a un MemoryStream (consolidados de GB en la
// memoria del worker). Ahora va a un fichero temporal con seek que se borra al disponerlo.
public class AdlsClientTempFileTests
{
    [Fact]
    public async Task CopyToTempFile_returns_a_seekable_copy_at_position_zero()
    {
        var data = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();

        await using var copy = await AdlsClient.CopyToTempFileAsync(new MemoryStream(data));

        Assert.True(copy.CanSeek);
        Assert.Equal(0, copy.Position);
        Assert.Equal(data.Length, copy.Length);
        using var read = new MemoryStream();
        await copy.CopyToAsync(read);
        Assert.Equal(data, read.ToArray());
    }

    [Fact]
    public async Task CopyToTempFile_leaves_no_file_behind_even_if_the_process_dies()
    {
        var copy = await AdlsClient.CopyToTempFileAsync(new MemoryStream([1, 2, 3]));
        var path = Assert.IsType<FileStream>(copy).Name;

        // Windows borra el fichero al cerrarse su último handle, también si el proceso muere. En Linux
        // lo borraría el propio proceso al disponer el stream, y uno matado no llega a hacerlo: el
        // fichero tiene que estar ya fuera del directorio mientras el stream sigue leyendo de él.
        Assert.Equal(OperatingSystem.IsWindows(), File.Exists(path));
        copy.Position = 1;
        Assert.Equal(2, copy.ReadByte());

        await copy.DisposeAsync();

        Assert.False(File.Exists(path));
    }
}
