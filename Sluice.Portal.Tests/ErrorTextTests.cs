using System.Globalization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// U5: las validaciones propias llegan a la UI en el idioma del usuario (clave + args), con los
// tipos de job traducidos; cualquier otra excepción se muestra con su mensaje.
public sealed class ErrorTextTests
{
    private static readonly IStringLocalizer L = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance)
        .Create(typeof(SharedResource));

    [Theory]
    [InlineData("es", "No se encuentra el pipeline.")]
    [InlineData("en", "Pipeline not found.")]
    public void Localized_exception_is_shown_in_the_chosen_language(string culture, string expected)
    {
        var text = In(culture, () => ErrorText.Render(L, new LocalizedException("Pipeline not found.", "Error.PipelineNotFound")));

        Assert.Equal(expected, text);
    }

    [Fact]
    public void Job_types_in_the_arguments_are_translated()
    {
        var ex = new LocalizedException("x", "Error.OtherQueued", new EventPart("Common.JobType.Force"), new EventPart("Common.JobType.Incremental"));

        var text = In("es", () => ErrorText.Render(L, ex));

        Assert.Equal("Ya hay Forzar en cola para este pipeline: quítalo de la cola antes de encolar Incremental.", text);
    }

    [Fact]
    public void Busy_pipeline_is_a_localized_exception()
    {
        var text = In("en", () => ErrorText.Render(L, new PipelineBusyException("El job job-1 se está deteniendo.", "Error.PipelineStopping", "job-1")));

        Assert.Equal("Job job-1 is stopping after being cancelled; wait a few seconds and try again.", text);
    }

    [Fact]
    public void Other_exceptions_keep_their_message()
    {
        Assert.Equal("driver says no", ErrorText.Render(L, new InvalidOperationException("driver says no")));
    }

    private static string In(string culture, Func<string> render)
    {
        var (previous, previousUi) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return render();
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (previous, previousUi);
        }
    }
}
