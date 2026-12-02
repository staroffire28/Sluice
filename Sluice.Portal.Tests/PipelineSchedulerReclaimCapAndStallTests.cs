using System.Text.Json;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests;

// F1 en el poll del scheduler (orquestador o monolito): cierra el job cuya tarea agotó sus
// reclamaciones y avisa del job en curso parado, cada uno con su alerta por el canal existente.
public sealed partial class PipelineSchedulerServiceTests
{
    [Fact]
    public async Task Poll_job_con_la_tarea_agotada_por_el_tope_lo_marca_Error_y_envia_una_alerta()
    {
        _jobs.Create(new Job
        {
            Id = "job-oom",
            PipelineId = "pipe-oom",
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            StageStatus = new Dictionary<string, string> { ["ingest"] = "running", ["sql"] = "pending", ["reconcile"] = "pending" },
        });
        await CapTaskAsync("task-job-oom-ingest", "pipe-oom", "job-oom");
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        var job = _jobs.Get("job-oom")!;
        Assert.Equal(JobStatus.Error, job.Status);
        Assert.Contains(job.Events, e => e.MessageKey == "Event.Job.LeaseReclaimCap");
        Assert.DoesNotContain(job.Events, e => e.MessageKey == "Event.Job.Orphaned");
        using var doc = JsonDocument.Parse(Assert.Single(_webhook.Bodies));
        Assert.Equal("pipeline.failure", doc.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("error", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal("job-oom", doc.RootElement.GetProperty("jobId").GetString());
        Assert.Equal("ingest", doc.RootElement.GetProperty("stage").GetString());
        Assert.Contains("3", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Poll_job_en_curso_parado_6_h_avisa_una_vez_y_sigue_en_curso()
    {
        _jobs.Create(new Job
        {
            Id = "job-stuck",
            PipelineId = "pipe-stuck",
            Status = JobStatus.Running,
            CurrentStage = PipelineStage.Ingest,
            StartedAt = DateTimeOffset.UtcNow.AddHours(-8),
            Events = [new JobEvent { At = DateTimeOffset.UtcNow.AddHours(-7), Level = EventLevel.Info, Message = "Job started (Incremental)." }],
        });
        // Tarea viva: justo lo que el vigilante de huérfanos ignora.
        await new TaskStore(_options, new SettingsStore(_options)).EnqueueAsync(new PipelineTask
        {
            Id = "task-job-stuck-ingest",
            Stage = PipelineStage.Ingest,
            PipelineId = "pipe-stuck",
            JobId = "job-stuck",
        });
        var service = CreateService();

        await PollAsync(service);
        await PollAsync(service);

        var job = _jobs.Get("job-stuck")!;
        Assert.Equal(JobStatus.Running, job.Status);
        Assert.Single(job.Events, e => e.Level == EventLevel.Warning && e.MessageKey == "Event.Job.Stalled");
        using var doc = JsonDocument.Parse(Assert.Single(_webhook.Bodies));
        Assert.Equal("system.alert", doc.RootElement.GetProperty("eventType").GetString());
        var message = doc.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("job-stuck", message);
        Assert.Contains("ingest", message);
        Assert.Contains("7 h", message);
    }

    private async Task CapTaskAsync(string taskId, string pipelineId, string jobId)
    {
        var time = new FixedTimeProvider(DateTimeOffset.UtcNow);
        var tasks = new TaskStore(_options, new SettingsStore(_options), time);
        await tasks.EnqueueAsync(new PipelineTask { Id = taskId, Stage = PipelineStage.Ingest, PipelineId = pipelineId, JobId = jobId });
        for (var i = 0; i < TaskStore.MaxLeaseReclaims; i++)
        {
            Assert.NotNull(await tasks.TryClaimAsync(PipelineStage.Ingest, "w1"));
            time.Advance(TimeSpan.FromHours(1));
            await tasks.ReclaimExpiredLeasesAsync();
        }
    }
}
