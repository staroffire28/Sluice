using System.Collections;
using System.Globalization;
using System.Resources;

namespace Sluice.Portal.Tests;

// Red para el i18n: los dos resx (español neutro e inglés) tienen las mismas claves
// y ninguna se queda vacía, así una clave nueva no se olvida en uno de los dos idiomas.
public class SharedResourceParityTests
{
    private static Dictionary<string, string?> Load(CultureInfo culture)
    {
        var resources = new ResourceManager("Sluice.Portal.Resources.SharedResource", typeof(SharedResource).Assembly);
        var set = resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No resource set for '{culture.Name}'");
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value as string);
    }

    [Fact]
    public void Spanish_and_english_have_the_same_keys()
    {
        var es = Load(CultureInfo.InvariantCulture);
        var en = Load(CultureInfo.GetCultureInfo("en"));

        Assert.Empty(es.Keys.Except(en.Keys).Order());
        Assert.Empty(en.Keys.Except(es.Keys).Order());
    }

    [Theory]
    [InlineData("")]
    [InlineData("en")]
    public void No_value_is_empty(string culture)
    {
        var values = Load(CultureInfo.GetCultureInfo(culture));

        Assert.Empty(values.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).Order());
    }
}
