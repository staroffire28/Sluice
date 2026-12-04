using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Sluice.Portal.Components.Pages;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Analytics;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// RenderBatch (Microsoft.AspNetCore.Components.RenderTree) solo aparece en la firma del Renderer de test.
#pragma warning disable BL0006

// R1 de rendimiento: abrir la analítica de una tabla la cargaba tres veces (en el prerender, al
// conectar el circuito y otra al conocer la zona del navegador), y cada carga recorre los jobs de la
// ventana. Una visita es el prerender (HTML estático, sin OnAfterRender) más el circuito; aquí se
// pintan los dos con la página real y el resto de componentes vacíos.
public sealed class TableGrowthPageLoadsTests
{
    private const string BrowserZone = "Asia/Tokyo";

    [Fact]
    public async Task Opening_the_page_loads_the_table_analytics_once_in_the_browser_zone()
    {
        var analytics = new CountingAnalyticsService();
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(TableGrowth.PipelineId)] = "pipe-1",
            [nameof(TableGrowth.Entity)] = "account",
        });

        await using var prerenderServices = Services(analytics, new PrerenderJs());
        using var prerender = new PageRenderer(prerenderServices, interactive: false);
        await prerender.RenderAsync<TableGrowth>(parameters);

        await using var circuitServices = Services(analytics, new BrowserJs(BrowserZone));
        using var circuit = new PageRenderer(circuitServices, interactive: true);
        await circuit.RenderAsync<TableGrowth>(parameters);

        Assert.Empty(prerender.Errors);
        Assert.Empty(circuit.Errors);
        Assert.Equal(1, analytics.Loads);
        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById(BrowserZone).Id, analytics.LastZone?.Id);
    }

    private static ServiceProvider Services(IAnalyticsService analytics, IJSRuntime js) => new ServiceCollection()
        .AddLogging()
        .AddSingleton(analytics)
        .AddSingleton<IPipelineService, NoPipelines>()
        .AddSingleton<IStringLocalizer<SharedResource>, KeyLocalizer>()
        .AddSingleton<ThemeState>()
        .AddSingleton<BrowserTime>()
        .AddSingleton(js)
        .AddSingleton<IComponentActivator, PageOnlyActivator>()
        .BuildServiceProvider();

    // interactive: el circuito, con OnAfterRender (donde se pide la zona al navegador). Sin él, el
    // prerender: como el de Blazor, el pintado nunca se "completa" (se escribe el HTML), así que no
    // llega a OnAfterRender.
    private sealed class PageRenderer(IServiceProvider services, bool interactive) : Renderer(services, NullLoggerFactory.Instance)
    {
        public List<Exception> Errors { get; } = [];

        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

        protected override RendererInfo RendererInfo { get; } = interactive ? new("Server", isInteractive: true) : new("Static", isInteractive: false);

        protected override void HandleException(Exception exception) => Errors.Add(exception);

        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) =>
            interactive ? Task.CompletedTask : Task.FromCanceled(new CancellationToken(canceled: true));

        protected override IComponent ResolveComponentForRenderMode(Type componentType, int? parentComponentId, IComponentActivator componentActivator, IComponentRenderMode renderMode) =>
            componentActivator.CreateInstance(componentType);

        public Task RenderAsync<TComponent>(ParameterView parameters) where TComponent : IComponent =>
            Dispatcher.InvokeAsync(async () =>
            {
                var id = AssignRootComponentId(InstantiateComponent(typeof(TComponent)));
                await RenderRootComponentAsync(id, parameters);
            });
    }

    // Solo la página es real: Fluent UI y ApexCharts no pintan nada (no hacen falta para contar).
    private sealed class PageOnlyActivator : IComponentActivator
    {
        public IComponent CreateInstance(Type componentType) =>
            componentType == typeof(TableGrowth) ? new TableGrowth() : new EmptyComponent();
    }

    private sealed class EmptyComponent : IComponent
    {
        public void Attach(RenderHandle renderHandle)
        {
        }

        public Task SetParametersAsync(ParameterView parameters) => Task.CompletedTask;
    }

    private sealed class CountingAnalyticsService : IAnalyticsService
    {
        public int Loads { get; private set; }

        public TimeZoneInfo? LastZone { get; private set; }

        public AnalyticsSnapshot GetSnapshot(string? pipelineId = null, TimeZoneInfo? zone = null) => throw new NotSupportedException();

        public TableGrowthReport GetTableGrowth(string pipelineId, string entity, int days = 90, TimeZoneInfo? zone = null)
        {
            Loads++;
            LastZone = zone;
            return new TableGrowthReport { PipelineId = pipelineId, Entity = entity, Days = days };
        }
    }

    // En el prerender no hay navegador: Blazor rechaza la interop.
    private sealed class PrerenderJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            throw new InvalidOperationException("JavaScript interop calls cannot be issued at this time.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class BrowserJs(string zone) : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            identifier == "sluiceUi.timeZone"
                ? ValueTask.FromResult((TValue)(object)zone)
                : throw new NotSupportedException(identifier);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }

    private sealed class KeyLocalizer : IStringLocalizer<SharedResource>
    {
        public LocalizedString this[string name] => new(name, name);

        public LocalizedString this[string name, params object[] arguments] => new(name, name);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    private sealed class NoPipelines : IPipelineService
    {
        public IReadOnlyList<Pipeline> List() => [];
        public Pipeline? Get(string id) => null;
        public Pipeline Create(AuditActor actor, Pipeline pipeline) => throw new NotSupportedException();
        public Task<Pipeline?> UpdateAsync(AuditActor actor, string id, Pipeline pipeline, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Pipeline? SetScheduler(AuditActor actor, string id, bool enabled) => throw new NotSupportedException();
        public Task<string?> DeleteAsync(AuditActor actor, string id, bool wipeState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public PipelineState GetState(string pipelineId) => throw new NotSupportedException();
        public IReadOnlyList<object> GetTables(string pipelineId) => throw new NotSupportedException();
    }
}
