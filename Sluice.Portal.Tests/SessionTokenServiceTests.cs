using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Sluice.Portal.Configuration;
using Sluice.Portal.Services.Auth;

namespace Sluice.Portal.Tests;

public class SessionTokenServiceTests : IDisposable
{
    private readonly string _dataDir;

    public SessionTokenServiceTests()
    {
        _dataDir = Path.Combine(Path.GetTempPath(), "sluice-session-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dataDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            Directory.Delete(_dataDir, recursive: true);
        }
    }

    [Fact]
    public void CreateToken_and_TryValidate_roundtrip_succeeds()
    {
        var time = new FixedTimeProvider();
        var service = CreateService(time, sessionHours: 12);

        var token = service.CreateToken();

        Assert.True(service.TryValidate(token));
    }

    [Fact]
    public void TryValidate_rejects_expired_token()
    {
        var time = new FixedTimeProvider();
        var service = CreateService(time, sessionHours: 1);
        var token = service.CreateToken();

        time.Advance(TimeSpan.FromHours(2));

        Assert.False(service.TryValidate(token));
    }

    [Fact]
    public void TryValidate_rejects_tampered_signature()
    {
        var service = CreateService(new FixedTimeProvider(), sessionHours: 12);
        var token = service.CreateToken();
        var tampered = token[..^1] + (token[^1] == 'a' ? 'b' : 'a');

        Assert.False(service.TryValidate(tampered));
    }

    // La clave aleatoria de DATA_DIR se comparte entre instancias con el mismo DATA_DIR: con la
    // misma UI_API_KEY, un token emitido por una vale en la otra (y tras reiniciar).
    [Fact]
    public void Token_validates_in_another_instance_with_the_same_ui_key_and_data_dir()
    {
        var time = new FixedTimeProvider();
        var issuer = CreateService(time, sessionHours: 12, uiKey: "ui-key-a");
        var validator = CreateService(time, sessionHours: 12, uiKey: "ui-key-a");

        Assert.True(validator.TryValidate(issuer.CreateToken()));
    }

    // Rotar UI_API_KEY no cerraba las sesiones: una cookie obtenida con la clave filtrada seguía
    // valiendo hasta caducar. Ahora la firma depende también de la clave vigente.
    [Fact]
    public void Token_issued_with_one_ui_key_does_not_validate_with_another_on_the_same_data_dir()
    {
        var time = new FixedTimeProvider();
        var issuer = CreateService(time, sessionHours: 12, uiKey: "ui-key-a");
        var validator = CreateService(time, sessionHours: 12, uiKey: "ui-key-b");

        Assert.False(validator.TryValidate(issuer.CreateToken()));
    }

    // DATA_DIR entra en los backups: una huella de UI_API_KEY en session.json permitiría atacar la
    // clave por fuerza bruta offline. Cambiar la clave no debe tocar el fichero.
    [Fact]
    public void Session_state_file_holds_nothing_derived_from_the_ui_key()
    {
        var time = new FixedTimeProvider();
        var withKeyA = CreateService(time, sessionHours: 12, uiKey: "ui-key-a");
        Assert.True(withKeyA.TryValidate(withKeyA.CreateToken()));
        var before = File.ReadAllBytes(SessionStatePath);

        var withKeyB = CreateService(time, sessionHours: 12, uiKey: "ui-key-b");
        Assert.True(withKeyB.TryValidate(withKeyB.CreateToken()));
        var after = File.ReadAllBytes(SessionStatePath);

        Assert.Equal(before, after);
        var text = Encoding.UTF8.GetString(after);
        Assert.DoesNotContain("ui-key-a", text);
        Assert.DoesNotContain("ui-key-b", text);
    }

    // Un token de tres partes firmado solo con la clave aleatoria (antes de ligarla a UI_API_KEY)
    // deja de valer: al actualizar hay que volver a iniciar sesión una vez.
    [Fact]
    public void Token_signed_only_with_the_random_key_is_rejected()
    {
        var time = new FixedTimeProvider();
        var service = CreateService(time, sessionHours: 12);
        _ = service.CreateToken(); // crea session.json

        using var state = JsonDocument.Parse(File.ReadAllText(SessionStatePath));
        var props = state.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var randomKey = Convert.FromBase64String(props["signingKey"].GetString()!);
        var epoch = props["epoch"].GetInt64();
        var expiry = time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        var payload = string.Create(CultureInfo.InvariantCulture, $"{epoch}.{expiry}");
        var signature = Convert.ToHexString(HMACSHA256.HashData(randomKey, Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();

        Assert.False(service.TryValidate($"{payload}.{signature}"));
    }

    // Cerrar sesión solo borraba la cookie: una cookie robada seguía valiendo hasta expirar.
    [Fact]
    public void RevokeAll_invalidates_previously_issued_tokens_but_new_ones_work()
    {
        var time = new FixedTimeProvider();
        var service = CreateService(time, sessionHours: 12);
        var before = service.CreateToken();

        service.RevokeAll();

        Assert.False(service.TryValidate(before));
        Assert.False(CreateService(time, sessionHours: 12).TryValidate(before)); // también en otra instancia
        Assert.True(service.TryValidate(service.CreateToken()));
    }

    [Fact]
    public void Legacy_token_signed_with_the_ui_key_is_rejected()
    {
        var time = new FixedTimeProvider();
        var service = CreateService(time, sessionHours: 12, uiKey: "ui-signing-key");
        var expiry = time.GetUtcNow().AddHours(1).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var legacySignature = Convert.ToHexString(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes("ui-signing-key"), Encoding.UTF8.GetBytes(expiry))).ToLowerInvariant();

        Assert.False(service.TryValidate($"{expiry}.{legacySignature}"));
    }

    private string SessionStatePath => Path.Combine(_dataDir, "auth", "session.json");

    private SessionTokenService CreateService(FixedTimeProvider time, int sessionHours, string uiKey = "ui-signing-key") =>
        new(Options.Create(new AppOptions
        {
            DataDir = _dataDir,
            UiApiKey = uiKey,
            SessionExpiryHours = sessionHours,
        }), time);
}
