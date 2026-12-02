using System.Globalization;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

// La guía se sirve dentro de /ayuda, cuya cabecera ya es el h1 de la página: los encabezados del
// Markdown bajan un nivel (el título del documento pasa a h2) para no repetir h1. Los .md no
// cambian, así que en GitHub se siguen viendo igual.
public sealed partial class DocsServiceTests
{
    [Fact]
    public void Document_headings_are_shifted_one_level_down()
    {
        var html = RenderInEnglish("functionality");

        Assert.DoesNotContain("<h1", html);
        Assert.Contains("<h2 id=\"functionality\">Functionality</h2>", html);
        Assert.Contains("<h3 id=\"how-the-pipeline-works\">", html);
    }

    [Fact]
    public void Internal_links_still_point_to_help_routes()
    {
        var html = RenderInEnglish("introduction");

        Assert.Contains("href=\"/ayuda/reference", html);
        Assert.DoesNotContain("href=\"04-reference.md", html);
    }

    // Las versiones .es.md también enlazan a {base}.es.md (así funcionan en GitHub): dentro de la
    // Ayuda deben llevar a la misma ruta del portal que {base}.md, conservando el ancla.
    [Fact]
    public void Links_to_spanish_md_files_point_to_help_routes_with_their_anchor()
    {
        var html = Render("functionality", "es");

        Assert.Contains("href=\"/ayuda/reference#versiones-del-parquet-consolidado\"", html);
        Assert.DoesNotContain(".es.md", html);
    }

    // ../BACKUP.md no se empaqueta con el portal: el enlace debe abrir el documento en GitHub, en
    // otra pestaña, en lugar de una ruta relativa que no existe dentro de /ayuda.
    [Theory]
    [InlineData("en", "BACKUP.md")]
    [InlineData("es", "BACKUP.es.md")]
    public void Links_outside_the_guide_open_the_repository_document_in_a_new_tab(string culture, string file)
    {
        var html = Render("installation", culture);

        Assert.Contains(
            $"href=\"https://github.com/staroffire28/Sluice/blob/main/docs/{file}\" target=\"_blank\" rel=\"noopener\"",
            html);
        Assert.DoesNotContain("href=\"../", html);
    }

    // Guarda permanente: en cada página y cada idioma, todo enlace del HTML servido debe llevar a
    // algún sitio (página de la Ayuda existente, con su ancla si la lleva; ancla de la misma página;
    // o URL absoluta). Las anclas de otra página se comprueban contra esa página en el mismo idioma,
    // que es la que verá el usuario al navegar.
    [Theory]
    [InlineData("en")]
    [InlineData("es")]
    public void Every_link_in_the_help_resolves(string culture)
    {
        var rendered = DocsService.Pages.ToDictionary(p => p.Slug, p => Render(p.Slug, culture));
        var broken = new List<string>();

        foreach (var (slug, html) in rendered)
        {
            foreach (Match m in HrefRegex().Matches(html))
            {
                var href = m.Groups[1].Value;
                if (!Resolves(href, html, rendered))
                {
                    broken.Add($"{culture}/{slug}: {href}");
                }
            }
        }

        Assert.True(broken.Count == 0, "Enlaces rotos en la Ayuda:\n" + string.Join("\n", broken));
    }

    // Guarda de los .md tal como se leen en GitHub, sin la reescritura de la Ayuda (que manda
    // {base}.md y {base}.es.md a la misma ruta y por eso no ve estos fallos): un .es.md que enlaza
    // a un hermano con versión española debe ir a esa versión, y toda ancla debe existir en el
    // archivo destino calculada como GitHub. Los enlaces que salen de la guía (../) no se miran.
    [Fact]
    public void Every_link_between_guide_files_resolves_on_github()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "guia-usuario");
        var files = Directory.GetFiles(dir, "*.md")
            .ToDictionary(f => Path.GetFileName(f), f => Markdown.Parse(File.ReadAllText(f)), StringComparer.Ordinal);
        var broken = new List<string>();

        foreach (var (name, doc) in files)
        {
            foreach (var link in doc.Descendants<LinkInline>())
            {
                var url = link.Url ?? "";
                if (url.Contains("://", StringComparison.Ordinal) || url.StartsWith("../", StringComparison.Ordinal))
                {
                    continue;
                }

                var hash = url.IndexOf('#');
                var file = hash < 0 ? url : url[..hash];
                var target = file.Length == 0 ? name : file;

                if (name.EndsWith(".es.md", StringComparison.Ordinal)
                    && !target.EndsWith(".es.md", StringComparison.Ordinal)
                    && files.ContainsKey(target[..^".md".Length] + ".es.md"))
                {
                    broken.Add($"{name}: {url} (enlaza a la versión inglesa)");
                }
                else if (!files.TryGetValue(target, out var targetDoc))
                {
                    broken.Add($"{name}: {url} (no existe el archivo)");
                }
                else if (hash >= 0 && !GitHubAnchors(targetDoc).Contains(url[(hash + 1)..]))
                {
                    broken.Add($"{name}: {url} (no existe el ancla)");
                }
            }
        }

        Assert.True(broken.Count == 0, "Enlaces rotos en GitHub:\n" + string.Join("\n", broken));
    }

    // Anclas de los encabezados como las genera GitHub: texto en minúsculas, fuera todo lo que no
    // sea letra, número, espacio, guion o guion bajo, espacios a guiones; las repetidas, con -1, -2...
    private static HashSet<string> GitHubAnchors(MarkdownDocument doc)
    {
        var anchors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var heading in doc.Descendants<HeadingBlock>())
        {
            var text = string.Concat(heading.Inline!.Descendants<Inline>().Select(i => i switch
            {
                LiteralInline literal => literal.Content.ToString(),
                CodeInline code => code.Content,
                _ => "",
            }));
            var slug = GitHubAnchorStrip().Replace(text.ToLowerInvariant(), "").Replace(' ', '-');
            var unique = slug;
            for (var n = 1; !anchors.Add(unique); n++)
            {
                unique = $"{slug}-{n}";
            }
        }

        return anchors;
    }

    [GeneratedRegex(@"[^\p{L}\p{M}\p{N}\p{Pc} -]")]
    private static partial Regex GitHubAnchorStrip();

    private static bool Resolves(string href, string currentHtml, IReadOnlyDictionary<string, string> rendered)
    {
        if (href.StartsWith("http://", StringComparison.Ordinal) || href.StartsWith("https://", StringComparison.Ordinal))
        {
            return true;
        }

        if (href.StartsWith('#'))
        {
            return HasId(currentHtml, href[1..]);
        }

        if (!href.StartsWith("/ayuda/", StringComparison.Ordinal))
        {
            return false;
        }

        var target = href["/ayuda/".Length..];
        var hash = target.IndexOf('#');
        var slug = hash < 0 ? target : target[..hash];
        if (!rendered.TryGetValue(slug, out var targetHtml))
        {
            return false;
        }

        return hash < 0 || HasId(targetHtml, target[(hash + 1)..]);
    }

    private static bool HasId(string html, string id) =>
        html.Contains($"id=\"{id}\"", StringComparison.Ordinal);

    [GeneratedRegex("href=\"([^\"]*)\"")]
    private static partial Regex HrefRegex();

    private static string RenderInEnglish(string slug) => Render(slug, "en");

    private static string Render(string slug, string culture)
    {
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return new DocsService().RenderHtml(slug)!;
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
