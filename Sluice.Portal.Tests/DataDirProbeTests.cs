using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// A1 (3c): la sonda de /health y /health/ready prueba también DATA_DIR/logs, donde escribe el
// registro de actividad. Corre cada 30-60 s: no debe dejar ficheros, ni en logs/ (cuya retención
// purga activity-*.jsonl) ni en DATA_DIR.
public sealed class DataDirProbeTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-datadir-probe-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        var logs = Path.Combine(_dataDir, "logs");
        if (File.Exists(logs))
        {
            File.Delete(logs);
        }

        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void Creates_logs_and_leaves_no_files_behind()
    {
        Assert.Null(DataDirProbe.CheckWritable(_dataDir));
        Assert.Null(DataDirProbe.CheckWritable(_dataDir));

        Assert.True(Directory.Exists(Path.Combine(_dataDir, "logs")));
        Assert.Empty(Directory.GetFiles(_dataDir, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Logs_that_cannot_be_written_make_the_probe_fail()
    {
        Directory.CreateDirectory(_dataDir);
        File.WriteAllText(Path.Combine(_dataDir, "logs"), "no es un directorio");

        var error = DataDirProbe.CheckWritable(_dataDir);

        Assert.NotNull(error);
        Assert.StartsWith("DATA_DIR/logs not writable", error);
    }

    // Si el proceso muere entre escribir y borrar, el fichero de prueba queda; con un nombre fijo por
    // máquina y proceso, la siguiente sonda lo sobrescribe y lo borra en vez de dejar uno nuevo.
    [Fact]
    public void A_probe_file_left_by_a_crash_is_removed_by_the_next_probe()
    {
        var logs = Path.Combine(_dataDir, "logs");
        Directory.CreateDirectory(logs);
        File.WriteAllText(Path.Combine(_dataDir, DataDirProbe.ProbeFileName), "ok");
        File.WriteAllText(Path.Combine(logs, DataDirProbe.ProbeFileName), "ok");

        Assert.Null(DataDirProbe.CheckWritable(_dataDir));

        Assert.Empty(Directory.GetFiles(_dataDir, "*", SearchOption.AllDirectories));
    }

    // /health y /health/ready pueden sondear a la vez: el nombre fijo no puede dar un falso rojo.
    [Fact]
    public void Concurrent_probes_do_not_fail()
    {
        var results = new string?[64];
        Parallel.For(0, results.Length, i => results[i] = DataDirProbe.CheckWritable(_dataDir));

        Assert.All(results, Assert.Null);
        Assert.Empty(Directory.GetFiles(_dataDir, "*", SearchOption.AllDirectories));
    }
}
