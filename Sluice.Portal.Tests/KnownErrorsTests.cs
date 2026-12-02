using System.Globalization;
using System.Resources;
using Azure;
using Azure.Identity;
using Sluice.Portal.Models;
using Sluice.Portal.Services;

namespace Sluice.Portal.Tests;

public class KnownErrorsTests
{
    [Theory]
    [InlineData(18456, KnownErrors.SqlLogin)]
    [InlineData(4060, KnownErrors.SqlDatabase)]
    [InlineData(53, KnownErrors.SqlNetwork)]
    [InlineData(11001, KnownErrors.SqlNetwork)]
    [InlineData(-2, KnownErrors.SqlTimeout)]
    [InlineData(1205, KnownErrors.SqlDeadlock)]
    [InlineData(9002, KnownErrors.SqlLogFull)]
    [InlineData(2627, KnownErrors.SqlDuplicateKey)]
    [InlineData(2601, KnownErrors.SqlDuplicateKey)]
    [InlineData(8152, KnownErrors.SqlTruncated)]
    [InlineData(2628, KnownErrors.SqlTruncated)]
    [InlineData(8672, KnownErrors.SqlMergeDuplicateSource)]
    [InlineData(208, null)]
    public void Sql_error_numbers_map_to_codes(int number, string? expected) =>
        Assert.Equal(expected, KnownErrors.FromSqlNumber(number));

    [Fact]
    public void Adls_request_failures_map_by_status_and_error_code()
    {
        Assert.Equal(KnownErrors.AdlsForbidden, KnownErrors.CodeFrom(new RequestFailedException(403, "denied", "AuthorizationPermissionMismatch", null)));
        Assert.Equal(KnownErrors.AdlsNotFound, KnownErrors.CodeFrom(new RequestFailedException(404, "missing", "FilesystemNotFound", null)));
        Assert.Equal(KnownErrors.AdlsForbidden, KnownErrors.FromHttp(0, "AuthorizationFailure"));
        Assert.Null(KnownErrors.FromHttp(500, "InternalError"));
    }

    // La excepción conocida puede venir envuelta (p. ej. dentro de una AggregateException).
    [Fact]
    public void Wrapped_exceptions_are_classified_by_their_inner_exception()
    {
        var auth = new AuthenticationFailedException("ClientSecretCredential authentication failed");
        Assert.Equal(KnownErrors.AdlsAuth, KnownErrors.CodeFrom(new InvalidOperationException("outer", auth)));
        Assert.Null(KnownErrors.CodeFrom(new InvalidOperationException("nada conocido")));
    }

    // Cuenta de almacenamiento que no resuelve: por el código de DNS, no por el texto del sistema
    // operativo (que se traduce).
    [Fact]
    public void An_unresolvable_host_is_classified_by_its_socket_error()
    {
        var dns = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound);
        var http = new HttpRequestException("Se desconoce el host.", dns);

        Assert.Equal(KnownErrors.AdlsHost, KnownErrors.CodeFrom(new AggregateException("Retry failed", http)));
    }

    // Respaldo por texto: mensajes de ADLS/Entra ID y mensajes de SQL en inglés (jobs anteriores).
    [Theory]
    [InlineData("Service request failed.\nStatus: 403 (This request is not authorized)\nErrorCode: AuthorizationPermissionMismatch", KnownErrors.AdlsForbidden)]
    [InlineData("Status: 404 (The specified filesystem does not exist.)\nErrorCode: FilesystemNotFound", KnownErrors.AdlsNotFound)]
    [InlineData("ClientSecretCredential authentication failed: AADSTS7000222: The provided client secret keys are expired.", KnownErrors.AdlsAuth)]
    [InlineData("No such host is known. (cuenta.dfs.core.windows.net:443)", KnownErrors.AdlsHost)]
    [InlineData("A network-related or instance-specific error occurred while establishing a connection to SQL Server. (provider: TCP Provider, error: 0 - No such host is known.)", KnownErrors.SqlNetwork)]
    [InlineData("SqlException: Login failed for user 'loader'.", KnownErrors.SqlLogin)]
    [InlineData("String or binary data would be truncated in table 'dbo.account', column 'name'.", KnownErrors.SqlTruncated)]
    [InlineData("SQL MERGE completed with entity errors (0 row(s) merged) — job marked Error.", null)]
    [InlineData("", null)]
    public void Known_messages_are_recognized_by_text(string message, string? expected) =>
        Assert.Equal(expected, KnownErrors.CodeFromText(message));

    // Cada código tiene título, causa y qué hacer en español (neutro) y en inglés.
    [Theory]
    [InlineData("es")]
    [InlineData("en")]
    public void Every_code_has_texts_in_both_languages(string culture)
    {
        var resources = new ResourceManager("Sluice.Portal.Resources.SharedResource", typeof(SharedResource).Assembly);
        var ci = CultureInfo.GetCultureInfo(culture);
        foreach (var code in KnownErrors.All)
        {
            foreach (var part in new[] { "Title", "Cause", "Fix" })
            {
                Assert.False(string.IsNullOrWhiteSpace(resources.GetString($"Error.{code}.{part}", ci)), $"Error.{code}.{part} ({culture})");
            }
        }

        Assert.NotEqual(
            resources.GetString($"Error.{KnownErrors.SqlLogin}.Title", CultureInfo.GetCultureInfo("es")),
            resources.GetString($"Error.{KnownErrors.SqlLogin}.Title", CultureInfo.GetCultureInfo("en")));
    }
}

public class JobDiagnosisTests
{
    private static Job JobWith(IReadOnlyList<JobEvent> events, IReadOnlyList<JobEntityResult>? entities = null) => new()
    {
        Id = "job-1",
        PipelineId = "pipe-1",
        Type = JobType.Incremental,
        Status = JobStatus.Error,
        Events = [.. events],
        Entities = [.. entities ?? []],
    };

    private static JobEvent Error(string message, string? code = null) => new() { Level = EventLevel.Error, Message = message, Code = code };

    // Cuando fallan todas las entidades, el último error es un resumen genérico: gana el concreto.
    [Fact]
    public void Prefers_the_coded_error_over_a_later_generic_summary()
    {
        var job = JobWith([
            Error("account: SQL stage failed — SqlException: Error de inicio de sesión del usuario 'loader'.", KnownErrors.SqlLogin),
            Error("SQL MERGE completed with entity errors (0 row(s) merged) — job marked Error."),
        ]);

        var diagnosis = JobDiagnosis.Pick(job);

        Assert.Equal(KnownErrors.SqlLogin, diagnosis?.Code);
        Assert.Contains("loader", diagnosis!.Message);
    }

    [Fact]
    public void Falls_back_to_an_entity_code_then_to_the_text_of_older_jobs()
    {
        var withEntity = JobWith(
            [Error("Ingest completed: 1 entity(ies) failed: account.")],
            [new JobEntityResult { Entity = "account", Status = "error", Message = "RequestFailedException: denied", Code = KnownErrors.AdlsForbidden }]);
        Assert.Equal(KnownErrors.AdlsForbidden, JobDiagnosis.Pick(withEntity)?.Code);

        var legacy = JobWith([Error("account: SQL stage failed — SqlException: Login failed for user 'loader'."), Error("SQL MERGE completed with entity errors.")]);
        Assert.Equal(KnownErrors.SqlLogin, JobDiagnosis.Pick(legacy)?.Code);
    }

    [Fact]
    public void Unknown_errors_keep_the_last_error_message()
    {
        var diagnosis = JobDiagnosis.Pick(JobWith([Error("primero"), Error("Fallo simulado.")]));

        Assert.Null(diagnosis?.Code);
        Assert.Equal("Fallo simulado.", diagnosis?.Message);
        Assert.Null(JobDiagnosis.Pick(JobWith([])));
    }
}
