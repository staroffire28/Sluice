using System.Collections;
using System.Reflection;
using Sluice.Portal.Services.Adls;
using Sluice.Portal.Services.Logging;
using Sluice.Portal.Services.Pipeline;
using ParquetPage = Sluice.Portal.Components.Pages.Parquet;

namespace Sluice.Portal.Tests;

// U1 en Parquet: al cambiar de pipeline, el listado del anterior se vacía antes de leer el lago, así
// que mientras dura la lectura sale "cargando" y no hay rutas que Descargar o Borrar con el id del
// nuevo. Con un origen local la lectura termina sin ceder el hilo (el UI test no ve el render
// intermedio), así que se prueba el estado del componente con un listado que no termina. No prueba
// que el selector llame a OnPipelineChanged: eso lo cubre, para Catálogo y Snapshots, el UI test
// PipelineSwitchClearsRowsUiTests, con el mismo enlace en el .razor.
public sealed class ParquetPipelineSwitchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Fact]
    public async Task Changing_pipeline_empties_the_previous_listing_while_the_new_one_loads()
    {
        var (page, listing) = NewPage();
        try
        {
            var change = typeof(ParquetPage).GetMethod("OnPipelineChanged", Private);
            Assert.NotNull(change);

            SetField(page, "_pipelineId", "pipe-b");
            var pending = (Task)change.Invoke(page, null)!;

            Assert.False(pending.IsCompleted);
            Assert.Empty(Rows(page, "_allRows"));
            Assert.Empty(Rows(page, "_rows"));
            Assert.True((bool)GetField(page, "_loading")!);

            listing.SetResult([]);
            await pending;
        }
        finally
        {
            ((IDisposable)page).Dispose();
        }
    }

    // Actualizar sobre el mismo pipeline no vacía: el listado sigue a la vista hasta que llega el nuevo.
    [Fact]
    public async Task Refreshing_the_same_pipeline_keeps_the_listing_while_it_reloads()
    {
        var (page, listing) = NewPage();
        try
        {
            var pending = (Task)typeof(ParquetPage).GetMethod("Reload", Private)!.Invoke(page, null)!;

            Assert.False(pending.IsCompleted);
            Assert.Single(Rows(page, "_rows"));
            Assert.False((bool)GetField(page, "_loading")!);

            listing.SetResult([]);
            await pending;
        }
        finally
        {
            ((IDisposable)page).Dispose();
        }
    }

    // Página en pipe-a con una fila ya listada; la siguiente lectura no termina hasta SetResult.
    private static (ParquetPage Page, TaskCompletionSource<IReadOnlyList<ParquetArtifact>> Listing) NewPage()
    {
        var listing = new TaskCompletionSource<IReadOnlyList<ParquetArtifact>>();
        var page = new ParquetPage();
        typeof(ParquetPage).GetProperties(Private).Single(p => p.PropertyType == typeof(IParquetArtifactService))
            .SetValue(page, new PendingParquetService(listing.Task));

        var rowType = typeof(ParquetPage).GetNestedType("ArtifactRow", BindingFlags.NonPublic)!;
        var row = Activator.CreateInstance(rowType)!;
        rowType.GetProperty("Path")!.SetValue(row, "pipe-a/custtable.parquet");
        var rows = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(rowType))!;
        rows.Add(row);

        SetField(page, "_pipelineId", "pipe-a");
        SetField(page, "_allRows", rows);
        typeof(ParquetPage).GetMethod("ApplyPaging", Private)!.Invoke(page, null);
        Assert.Single(Rows(page, "_rows"));
        return (page, listing);
    }

    private static object? GetField(object target, string name) => typeof(ParquetPage).GetField(name, Private)!.GetValue(target);

    private static void SetField(object target, string name, object? value) => typeof(ParquetPage).GetField(name, Private)!.SetValue(target, value);

    private static IEnumerable<object> Rows(object target, string name) => ((IEnumerable)GetField(target, name)!).Cast<object>();

    private sealed class PendingParquetService(Task<IReadOnlyList<ParquetArtifact>> listing) : IParquetArtifactService
    {
        public Task<IReadOnlyList<ParquetArtifact>> ListAsync(string pipelineId, CancellationToken cancellationToken = default) => listing;

        public Task<Stream?> OpenAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteAsync(AuditActor actor, string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> DeleteUnauditedAsync(string pipelineId, string blobPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
