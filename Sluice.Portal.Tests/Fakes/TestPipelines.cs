using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Stores;

namespace Sluice.Portal.Tests.Fakes;

// PipelineService con jobs y tareas reales sobre el mismo DATA_DIR, para los tests que solo
// necesitan crear o leer pipelines y no les importa la guarda de ocupado del borrado.
internal static class TestPipelines
{
    public static PipelineService Create(
        IOptions<AppOptions> options,
        PipelineStore store,
        ConnectionStore connections,
        PipelineRunQueue? runQueue = null,
        IJobService? jobs = null,
        ITaskStore? tasks = null,
        IAuditLog? audit = null) =>
        new(
            options,
            store,
            new PipelineStateStore(options),
            connections,
            jobs ?? new JobService(new JobStore(options)),
            tasks ?? new TaskStore(options, new SettingsStore(options)),
            audit ?? new RecordingAuditLog(),
            runQueue is null ? null : new RunQueueService(runQueue, audit ?? new RecordingAuditLog()));
}
