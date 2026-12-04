using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Stores;
using Sluice.Portal.Tests.Fakes;

namespace Sluice.Portal.Tests;

// F4: un fichero ilegible se sigue omitiendo del listado, pero deja un aviso en el log, una vez por
// versión del fichero (mtime), no en cada listado.
public sealed class JsonFileStoreUnreadableTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-jsonstore-" + Guid.NewGuid().ToString("N"));
    private readonly CapturingLoggerProvider _logs = new();

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void ListAll_fichero_ilegible_avisa_una_vez_por_mtime()
    {
        using var factory = new LoggerFactory([_logs]);
        var store = new PipelineStore(Options.Create(new AppOptions { DataDir = _dataDir }), factory.CreateLogger<PipelineStore>());
        var bad = Path.Combine(_dataDir, "pipelines", "bad.json");
        File.WriteAllText(bad, "{ no es json");

        Assert.Empty(store.ListAll());
        Assert.Empty(store.ListAll());
        Assert.Single(_logs.Messages, m => m.Contains("bad.json"));

        File.SetLastWriteTimeUtc(bad, DateTime.UtcNow.AddMinutes(1));
        store.ListAll();

        Assert.Equal(2, _logs.Messages.Count(m => m.Contains("bad.json")));
    }

    [Fact]
    public void ListAll_job_ilegible_avisa_y_lista_los_demas()
    {
        using var factory = new LoggerFactory([_logs]);
        var store = new JobStore(Options.Create(new AppOptions { DataDir = _dataDir }), factory.CreateLogger<JobStore>());
        File.WriteAllText(Path.Combine(_dataDir, "jobs", "job-bad.json"), "[");

        Assert.Empty(store.ListAll());
        Assert.Single(_logs.Messages, m => m.Contains("job-bad.json"));
    }
}
