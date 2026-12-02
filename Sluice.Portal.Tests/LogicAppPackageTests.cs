using System.IO.Compression;
using System.Net;
using System.Text.Json;
using Sluice.Portal.Endpoints;
using Sluice.Portal.Models;

namespace Sluice.Portal.Tests;

// Paquete de la Logic App de alertas (Ajustes → Descargar paquete): el .zip trae la plantilla, el
// script, la guía y la vista previa, y la plantilla entiende los eventos que el portal envía.
public sealed class LogicAppPackageTests : IClassFixture<ApiWebApplicationFactory>
{
    private static readonly string[] Files =
        ["README.md", "azuredeploy.json", "azuredeploy.parameters.json", "deploy.ps1", "email-preview.html"];

    private readonly ApiWebApplicationFactory _factory;

    public LogicAppPackageTests(ApiWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task Descarga_un_zip_con_el_paquete_en_su_carpeta()
    {
        var response = await _factory.CreateAuthenticatedClient().GetAsync("/api/settings/logic-app-package");

        response.EnsureSuccessStatusCode();
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"{ManagementEndpoints.LogicAppPackageName}.zip", response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        using var zip = new ZipArchive(await response.Content.ReadAsStreamAsync(), ZipArchiveMode.Read);
        Assert.Equal(
            Files.Select(f => $"{ManagementEndpoints.LogicAppPackageName}/{f}").Order(StringComparer.Ordinal),
            zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        Assert.All(zip.Entries, e => Assert.True(e.Length > 0, $"{e.FullName} vacío"));
    }

    [Fact]
    public async Task Sin_sesion_no_se_descarga()
    {
        var response = await _factory.CreateClient().GetAsync("/api/settings/logic-app-package");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // La plantilla es JSON válido, crea la Logic App y la conexión de Office 365, devuelve la URL del
    // disparador y distingue los eventType que emite AlertService (si se renombra uno, falla aquí).
    [Fact]
    public void La_plantilla_crea_la_Logic_App_y_reconoce_los_eventos_del_portal()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "logic-app", "azuredeploy.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;

        var types = root.GetProperty("resources").EnumerateArray().Select(r => r.GetProperty("type").GetString()).ToList();
        Assert.Contains("Microsoft.Logic/workflows", types);
        Assert.Contains("Microsoft.Web/connections", types);
        Assert.Contains("listCallbackUrl", root.GetProperty("outputs").GetProperty("triggerUrl").GetProperty("value").GetString());
        Assert.True(root.GetProperty("parameters").TryGetProperty("recipients", out _));

        var template = root.GetRawText();
        foreach (var eventType in new[] { "pipeline.failure", ReconcileAlert.Divergence, ReconcileAlert.Values, "test.ping" })
        {
            Assert.Contains($"'{eventType}'", template);
        }

        Assert.Contains("/v2/Mail", template);
    }

    // Evalúa las expresiones de Presentacion con el payload que envía AlertService: un Partial
    // (status warning) es un aviso, no un fallo, y snapshot.incomplete tiene su propio correo.
    [Theory]
    [InlineData("pipeline.failure", PipelineFailureAlert.Warning, "AVISO", "Un pipeline terminó con fallos parciales", "Normal")]
    [InlineData("pipeline.failure", PipelineFailureAlert.Error, "FALLO", "Un pipeline ha fallado", "High")]
    [InlineData("pipeline.failure", null, "FALLO", "Un pipeline ha fallado", "High")]
    [InlineData("snapshot.incomplete", "warning", "SNAPSHOT INCOMPLETO", "Un snapshot de Synapse Link está incompleto", "Normal")]
    [InlineData(ReconcileAlert.Divergence, "warning", "DIVERGENCIA", "Divergencia en la conciliación", "Normal")]
    [InlineData(ReconcileAlert.Values, "warning", "VALORES", "Diferencias de valores entre Parquet y SQL", "Normal")]
    [InlineData("test.ping", null, "PRUEBA", "La Logic App recibe las alertas de Sluice", "Normal")]
    [InlineData("system.alert", null, "ALERTA", "Alerta del sistema", "Normal")]
    public void El_correo_dice_que_paso_segun_el_evento_y_su_status(
        string eventType, string? status, string label, string title, string importance)
    {
        var presentation = Present(new Dictionary<string, object?>
        {
            ["eventType"] = eventType,
            ["status"] = status,
            ["pipelineName"] = "Lean",
        });

        Assert.Equal(label, presentation["etiqueta"]);
        Assert.Equal(title, presentation["titulo"]);
        Assert.Equal(importance, presentation["importancia"]);
        Assert.Equal($"[Sluice] {title} · Lean", presentation["asunto"]);
    }

    [Fact]
    public void Cada_tipo_de_correo_tiene_su_color()
    {
        var payloads = new (string EventType, string? Status)[]
        {
            ("pipeline.failure", PipelineFailureAlert.Warning), ("pipeline.failure", PipelineFailureAlert.Error),
            ("snapshot.incomplete", "warning"), (ReconcileAlert.Divergence, "warning"), (ReconcileAlert.Values, "warning"),
            ("test.ping", null), ("system.alert", null),
        };

        var colors = payloads
            .Select(p => Present(new Dictionary<string, object?> { ["eventType"] = p.EventType, ["status"] = p.Status })["color"])
            .ToList();

        Assert.All(colors, c => Assert.Matches("^#[0-9a-f]{6}$", c));
        Assert.Equal(colors.Count, colors.Distinct().Count());
    }

    // El disparador declara los campos nuevos del payload (el correo muestra el snapshot).
    [Fact]
    public void El_disparador_declara_status_y_snapshot()
    {
        var properties = Definition().GetProperty("triggers").GetProperty("manual").GetProperty("inputs")
            .GetProperty("schema").GetProperty("properties");

        Assert.Equal("string", properties.GetProperty("status").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("snapshot").GetProperty("type").GetString());
    }

    // La plantilla se genera con scripts/generate-logicapp.js: si alguien la edita a mano y no toca el
    // generador (como pasó con autoRemediation "failed"), la próxima regeneración borraría ese cambio.
    // Necesita node en el PATH.
    [Fact]
    public void El_generador_reproduce_la_plantilla_empaquetada()
    {
        var repo = Path.GetDirectoryName(Path.GetDirectoryName(SourcePath())!)!;
        var output = Directory.CreateTempSubdirectory("sluice-logicapp-");
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("node") { WorkingDirectory = repo, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine("scripts", "generate-logicapp.js"));
            start.ArgumentList.Add(output.FullName);
            using var node = System.Diagnostics.Process.Start(start)!;
            var error = node.StandardError.ReadToEndAsync();
            node.StandardOutput.ReadToEnd();
            node.WaitForExit();
            Assert.True(node.ExitCode == 0, error.Result);

            var generated = File.ReadAllText(Path.Combine(output.FullName, "azuredeploy.json")).Replace("\r", "");
            var packaged = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "logic-app", "azuredeploy.json")).Replace("\r", "");
            Assert.Equal(packaged, generated);
        }
        finally
        {
            output.Delete(recursive: true);
        }
    }

    private static string SourcePath([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    private static readonly string[] PresentationKeys = ["etiqueta", "titulo", "color", "importancia", "asunto"];

    private static Dictionary<string, string> Present(Dictionary<string, object?> body)
    {
        var inputs = Definition().GetProperty("actions").GetProperty("Presentacion").GetProperty("inputs");
        return PresentationKeys.ToDictionary(k => k, k => WorkflowExpression.Evaluate(inputs.GetProperty(k).GetString()!, body));
    }

    private static JsonElement Definition()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "logic-app", "azuredeploy.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.GetProperty("resources").EnumerateArray()
            .Single(r => r.GetProperty("type").GetString() == "Microsoft.Logic/workflows")
            .GetProperty("properties").GetProperty("definition").Clone();
    }
}

// Evaluador mínimo del lenguaje de expresiones de Logic Apps para "@{…}": solo las funciones que usa
// Presentacion para etiqueta, título, color, importancia y asunto. Una función que no conoce falla, así
// que el test avisa si la plantilla empieza a depender de otra en vez de dar un resultado inventado.
file sealed class WorkflowExpression
{
    private readonly string _text;
    private readonly IReadOnlyDictionary<string, object?> _body;
    private int _pos;

    private WorkflowExpression(string text, IReadOnlyDictionary<string, object?> body) => (_text, _body) = (text, body);

    public static string Evaluate(string input, IReadOnlyDictionary<string, object?> body)
    {
        Assert.StartsWith("@{", input);
        Assert.EndsWith("}", input);
        var parser = new WorkflowExpression(input[2..^1], body);
        var expression = parser.Parse();
        Assert.True(parser._pos == parser._text.Length, $"Sobra texto en la posición {parser._pos}: {input}");
        return Assert.IsType<string>(expression());
    }

    // Cada expresión se compila a una función: if solo evalúa la rama elegida, y una función
    // desconocida falla al compilar aunque esté en una rama que este payload no recorre.
    private Func<object?> Parse()
    {
        Func<object?> value;
        if (Peek() == '\'')
        {
            var literal = ReadString();
            value = () => literal;
        }
        else
        {
            value = Call(ReadName());
        }

        while (Peek() == '?' || Peek() == '[')
        {
            if (Peek() == '?')
            {
                _pos++;
            }

            Expect('[');
            var key = ReadString();
            Expect(']');
            var target = value;
            value = () => target() is IReadOnlyDictionary<string, object?> obj ? obj.GetValueOrDefault(key) : null;
        }

        return value;
    }

    private Func<object?> Call(string name)
    {
        Expect('(');
        var args = new List<Func<object?>>();
        while (Peek() != ')')
        {
            args.Add(Parse());
            if (Peek() == ',')
            {
                _pos++;
            }
        }

        Expect(')');
        var body = _body;
        return (name, args.Count) switch
        {
            ("triggerBody", 0) => () => body,
            ("if", 3) => () => Assert.IsType<bool>(args[0]()) ? args[1]() : args[2](),
            ("equals", 2) => () => Equals(args[0](), args[1]()),
            ("and", >= 2) => () => args.All(a => Assert.IsType<bool>(a())),
            ("coalesce", >= 1) => () => args.Select(a => a()).FirstOrDefault(v => v is not null),
            ("concat", >= 1) => () => string.Concat(args.Select(a => Assert.IsType<string>(a()))),
            ("empty", 1) => () => args[0]() is null or "",
            _ => throw new NotSupportedException($"Función no soportada por el evaluador del test: {name}/{args.Count}"),
        };
    }

    private string ReadName()
    {
        var start = _pos;
        while (_pos < _text.Length && char.IsLetter(_text[_pos]))
        {
            _pos++;
        }

        Assert.True(_pos > start, $"Se esperaba una función en la posición {start}: {_text}");
        return _text[start.._pos];
    }

    // Literal entre comillas simples; '' es una comilla escapada.
    private string ReadString()
    {
        Expect('\'');
        var value = new System.Text.StringBuilder();
        while (true)
        {
            var c = _text[_pos++];
            if (c == '\'')
            {
                if (_pos < _text.Length && _text[_pos] == '\'')
                {
                    value.Append('\'');
                    _pos++;
                    continue;
                }

                return value.ToString();
            }

            value.Append(c);
        }
    }

    private char Peek() => _pos < _text.Length ? _text[_pos] : '\0';

    private void Expect(char c)
    {
        Assert.True(Peek() == c, $"Se esperaba '{c}' en la posición {_pos}: {_text}");
        _pos++;
    }
}
