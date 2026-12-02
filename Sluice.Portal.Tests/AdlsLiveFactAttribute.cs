namespace Sluice.Portal.Tests;

// Tests en vivo contra una cuenta ADLS Gen2 real (AdlsLiveTests): sin SLUICE_T6_ACCOUNT y
// SLUICE_T6_CONTAINER salen como Skipped, también en CI, que nunca las define.
public sealed class AdlsLiveFactAttribute : FactAttribute
{
    public AdlsLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SLUICE_T6_ACCOUNT"))
            || string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SLUICE_T6_CONTAINER")))
        {
            Skip = "Requiere una cuenta ADLS de pruebas: define SLUICE_T6_ACCOUNT y SLUICE_T6_CONTAINER.";
        }
    }
}
