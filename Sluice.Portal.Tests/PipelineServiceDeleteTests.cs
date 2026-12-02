using Sluice.Portal.Tests.Fakes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Connections;
using Sluice.Portal.Services.Stores;
using PipelineModel = Sluice.Portal.Models.Pipeline;

namespace Sluice.Portal.Tests;

// Borrar un pipeline bajo un job en curso dejaba a ese job sin pipeline a mitad de etapa y, con
// wipeState, su cierre volvía a escribir el estado recién borrado.
public sealed class PipelineServiceDeleteTests : IDisposable
{
    private const string PipelineId = "pipe-delete";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-pipeline-delete-" + Guid.NewGuid().ToString("N"));
    private readonly IOptions<AppOptions> _options;
    private readonly PipelineStore _pipelineStore;
    private readonly JobService _jobs;
    private readonly PipelineService _pipelines;

    public PipelineServiceDeleteTests()
    {
        Directory.CreateDirectory(_dataDir);
        _options = Options.Create(new AppOptions { DataDir = _dataDir });
        _pipelineStore = new PipelineStore(_options);
        _pipelineStore.Save(new PipelineModel { Id = PipelineId, Name = PipelineId, SourceId = "src", DestinationId = "dst" });
        _jobs = new JobService(new JobStore(_options));
        _pipelines = TestPipelines.Create(_options, _pipelineStore, new ConnectionStore(_options, new ConnectionSecretProtector(new EphemeralDataProtectionProvider())), jobs: _jobs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Deleting_a_pipeline_with_a_running_job_is_refused_and_keeps_it()
    {
        _jobs.Create(new Job { Id = "job-running", PipelineId = PipelineId, Status = JobStatus.Running });

        await Assert.ThrowsAsync<PipelineBusyException>(() => _pipelines.DeleteAsync(AuditActor.Ui(), PipelineId, wipeState: true));

        Assert.True(_pipelineStore.Exists(PipelineId));
    }

    [Fact]
    public async Task Deleting_a_pipeline_whose_jobs_finished_is_allowed()
    {
        _jobs.Create(new Job { Id = "job-done", PipelineId = PipelineId, Status = JobStatus.Ok, FinishedAt = DateTimeOffset.UtcNow });

        Assert.Null(await _pipelines.DeleteAsync(AuditActor.Ui(), PipelineId, wipeState: true));

        Assert.False(_pipelineStore.Exists(PipelineId));
    }
}
