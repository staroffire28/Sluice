using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;

namespace Sluice.Portal.Tests;

// Cada clave usa los mismos marcadores {n} en español y en inglés: uno que falta pierde un dato en
// ese idioma y uno de más hace que string.Format lance FormatException al pintar el texto.
public partial class SharedResourcePlaceholderParityTests
{
    // {0}, {1:N0}, {2,-10}. Las llaves dobles ({{ }}) son literales: se quitan antes de buscar.
    [GeneratedRegex(@"\{(\d+)(?:[,:][^}]*)?\}")]
    private static partial Regex Placeholder();

    private static Dictionary<string, string> Load(CultureInfo culture)
    {
        var resources = new ResourceManager("Sluice.Portal.Resources.SharedResource", typeof(SharedResource).Assembly);
        var set = resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)
            ?? throw new InvalidOperationException($"No resource set for '{culture.Name}'");
        return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => e.Value as string ?? "");
    }

    private static string Indices(string value) =>
        string.Join(",", Placeholder().Matches(value.Replace("{{", "").Replace("}}", ""))
            .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture))
            .Distinct()
            .Order());

    [Fact]
    public void Spanish_and_english_use_the_same_placeholders()
    {
        var es = Load(CultureInfo.InvariantCulture);
        var en = Load(CultureInfo.GetCultureInfo("en"));

        var mismatches = es.Keys.Intersect(en.Keys)
            .Where(key => Indices(es[key]) != Indices(en[key]))
            .Order(StringComparer.Ordinal)
            .Select(key => $"{key}: es {{{Indices(es[key])}}} en {{{Indices(en[key])}}}");

        Assert.Empty(mismatches);
    }

    [Theory]
    [InlineData("Filas: {0:N0} de {1}", "0,1")]
    [InlineData("{1} y {0} y {1}", "0,1")]
    [InlineData("Literal {{0}} y {2,-5}", "2")]
    [InlineData("Sin marcadores", "")]
    public void Placeholders_are_read_with_their_format_and_without_escaped_braces(string value, string expected)
    {
        Assert.Equal(expected, Indices(value));
    }
}
