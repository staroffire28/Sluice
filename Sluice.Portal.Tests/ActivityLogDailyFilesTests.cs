using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Models;
using Sluice.Portal.Services;
using Sluice.Portal.Services.Logging;

namespace Sluice.Portal.Tests;

// A1 (3b): cada proceso escribe un archivo por día UTC (activity-{host}-{yyyyMMdd}.jsonl) en vez de
// uno de 5 MB que al rotar sobrescribía el .1 anterior; una consulta por fechas abre solo los
// archivos de esos días (y los vecinos, por la zona de quien mira) y el tope de entradas se aplica
// después de filtrar.
public sealed class ActivityLogDailyFilesTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "sluice-actlog-daily-" + Guid.NewGuid().ToString("N"));
    private readonly SettableTime _time = new();
    private readonly ActivityLogStore _log;

    public ActivityLogDailyFilesTests() =>
        _log = new ActivityLogStore(Options.Create(new AppOptions { DataDir = _dataDir }), _time);

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    private string LogsDir => Path.Combine(_dataDir, "logs");

    private static string Host => Environment.MachineName;

    // Antes: a los 5 MB el archivo pasaba a .1 (sobrescribiendo el .1 previo) y con ~11 MB en un día
    // las primeras entradas desaparecían. Mensajes con ñ: líneas multibyte que cruzan los bloques de
    // lectura desde el final.
    [Fact]
    public void A_burst_that_used_to_rotate_keeps_every_entry()
    {
        const int count = 1100;
        var padding = new string('ñ', 5000);
        _time.Now = At("2026-10-09T08:00:00Z");
        for (var i = 0; i < count; i++)
        {
            _log.LogSystem("burst", $"entrada {i} {padding}");
        }

        var items = _log.Query(Filter());
        Assert.Contains(items, e => e.Message == $"entrada 0 {padding}");
        Assert.Contains(items, e => e.Message == $"entrada {count - 1} {padding}");
        Assert.Equal(count, items.Count);

        var file = Assert.Single(Directory.GetFiles(LogsDir));
        Assert.Equal($"activity-{Host}-20261009.jsonl", Path.GetFileName(file));
        Assert.True(new FileInfo(file).Length > 10 * 1024 * 1024);
    }

    // Con el proceso en marcha, la primera entrada tras la medianoche UTC va al archivo del día nuevo.
    [Fact]
    public void Crossing_midnight_utc_writes_a_new_file_and_a_range_reads_both()
    {
        WriteAt("2026-10-09T23:59:30Z", "antes de medianoche");
        WriteAt("2026-10-10T00:00:30Z", "después de medianoche");

        Assert.Equal(
            [$"activity-{Host}-20261009.jsonl", $"activity-{Host}-20261010.jsonl"],
            Directory.GetFiles(LogsDir).Select(f => Path.GetFileName(f)).Order().ToArray());

        Assert.Equal(
            ["después de medianoche", "antes de medianoche"],
            _log.Query(Filter(range: Days("2026-10-09", "2026-10-10"))).Select(e => e.Message));
        Assert.Equal(
            ["después de medianoche"],
            _log.Query(Filter(range: Days("2026-10-10", "2026-10-10"))).Select(e => e.Message));
    }

    // Una consulta de un día no abre los archivos de días lejanos: una entrada del día pedido puesta
    // a propósito en el archivo de otro día no sale (sin rango, sí).
    [Fact]
    public void A_one_day_query_only_opens_the_files_of_that_day()
    {
        WriteAt("2026-10-10T12:00:00Z", "del día");
        WriteRaw($"activity-{Host}-20261001.jsonl", Line("2026-10-10T13:00:00Z", "plantada"));

        Assert.Equal(["del día"], _log.Query(Filter(range: Days("2026-10-10", "2026-10-10"))).Select(e => e.Message));
        Assert.Equal(["plantada", "del día"], _log.Query(Filter()).Select(e => e.Message));
    }

    // Quien mira en UTC-5 ve las 01:00Z del día 10 como el día 9 a las 20:00: el archivo del día UTC
    // siguiente también se abre.
    [Fact]
    public void A_range_in_the_viewer_zone_reads_the_neighbouring_utc_day()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("test-utc-5", TimeSpan.FromHours(-5), "UTC-5", "UTC-5");
        WriteAt("2026-10-10T01:00:00Z", "noche del 9 en UTC-5");
        WriteAt("2026-10-10T06:00:00Z", "madrugada del 10 en UTC-5");

        var items = _log.Query(new ActivityLogFilter(Range: Days("2026-10-09", "2026-10-09"), Zone: zone));

        Assert.Equal(["noche del 9 en UTC-5"], items.Select(e => e.Message));
    }

    // api y workers escriben cada uno sus archivos diarios: la consulta los junta y ordena.
    [Fact]
    public void Several_hosts_are_read_together_across_days()
    {
        WriteAt("2026-10-09T09:00:00Z", "api 9");
        WriteAt("2026-10-10T09:00:00Z", "api 10");
        WriteRaw("activity-worker-ingest-20261009.jsonl", Line("2026-10-09T10:00:00Z", "worker 9", host: "worker-ingest"));
        WriteRaw("activity-worker-ingest-20261010.jsonl", Line("2026-10-10T00:10:00Z", "worker 10", host: "worker-ingest"));

        var items = _log.Query(Filter(range: Days("2026-10-09", "2026-10-10")));

        Assert.Equal(["api 10", "worker 10", "worker 9", "api 9"], items.Select(e => e.Message));
        Assert.Equal(["worker-ingest", "worker-ingest"], items.Where(e => e.Message.StartsWith("worker")).Select(e => e.HostName));
        Assert.Equal(["worker 9"], _log.Query(Filter(search: "worker-ingest", range: Days("2026-10-09", "2026-10-09"))).Select(e => e.Message));
    }

    // Los archivos de antes del nombre por día (y su .1 rotado) no llevan fecha: se leen siempre y
    // el filtro de fechas decide.
    [Fact]
    public void Files_from_before_the_daily_names_are_still_read()
    {
        WriteRaw("activity-OLDHOST.jsonl", Line("2026-10-08T12:00:00Z", "vieja activa"));
        WriteRaw("activity-OLDHOST.1.jsonl", Line("2026-10-07T12:00:00Z", "vieja rotada"));
        WriteAt("2026-10-09T12:00:00Z", "nueva");

        Assert.Equal(["nueva", "vieja activa", "vieja rotada"], _log.Query(Filter()).Select(e => e.Message));
        Assert.Equal(["vieja activa", "vieja rotada"], _log.Query(Filter(range: Days("2026-10-07", "2026-10-08"))).Select(e => e.Message));
        Assert.Equal(["nueva"], _log.Query(Filter(range: Days("2026-10-09", "2026-10-09"))).Select(e => e.Message));
    }

    // Antes se cargaban las 20 000 líneas más recientes y DESPUÉS se filtraba: una búsqueda de algo
    // anterior a ellas no encontraba nada aunque estuviera en el archivo.
    [Fact]
    public void The_entry_cap_applies_after_the_filters()
    {
        var sb = new StringBuilder();
        sb.Append(Line("2026-10-09T00:00:00Z", "aguja"));
        var start = At("2026-10-09T00:00:01Z");
        for (var i = 0; i < 20_000; i++)
        {
            sb.Append(Line(start.AddSeconds(i).ToString("O", CultureInfo.InvariantCulture), "paja"));
        }

        WriteRaw($"activity-{Host}-20261009.jsonl", sb.ToString());

        Assert.Equal(["aguja"], _log.Query(Filter(search: "aguja")).Select(e => e.Message));
        Assert.Equal(["aguja"], _log.Query(Filter(search: "aguja", range: Days("2026-10-09", "2026-10-09"))).Select(e => e.Message));
        Assert.Equal(20_000, _log.Query(Filter()).Count);
    }

    private void WriteAt(string at, string message)
    {
        _time.Now = At(at);
        _log.Record(AuditActor.Ui(), "test.action", AuditOutcome.Ok, null, null, null, message);
    }

    private void WriteRaw(string fileName, string content)
    {
        Directory.CreateDirectory(LogsDir);
        File.WriteAllText(Path.Combine(LogsDir, fileName), content);
    }

    private static string Line(string at, string message, string host = "OLDHOST") =>
        $$"""{"timestamp":"{{at}}","source":"user","level":"info","action":"test.action","message":"{{message}}","host":"{{host}}"}""" + "\n";

    private static DateTimeOffset At(string at) => DateTimeOffset.Parse(at, CultureInfo.InvariantCulture);

    private static DateRange Days(string from, string to) =>
        new(DateOnly.Parse(from, CultureInfo.InvariantCulture), DateOnly.Parse(to, CultureInfo.InvariantCulture));

    private static ActivityLogFilter Filter(string? search = null, DateRange? range = null) =>
        new(Search: search, Range: range, Zone: TimeZoneInfo.Utc);

    private sealed class SettableTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
