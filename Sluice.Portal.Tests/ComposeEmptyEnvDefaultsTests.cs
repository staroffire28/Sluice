using Microsoft.Extensions.Configuration;
using Sluice.Portal.Configuration;

namespace Sluice.Portal.Tests;

// Los compose pasan estas variables como ${VAR:-}: sin valor en .env llegan vacías al contenedor, y
// vacías deben dar los valores por defecto, no 0 (una sesión de 0 horas sería un bucle de login).
public class ComposeEmptyEnvDefaultsTests
{
    [Fact]
    public void Empty_compose_variables_keep_the_defaults()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SESSION_EXPIRY_HOURS"] = "",
                ["CHANGELOG_STALL_HOURS"] = "",
                ["ALERT_WEBHOOK_URL"] = "",
                ["DEADMAN_PING_URL"] = "",
                ["TRANSLATE_ENUMS"] = "",
            })
            .Build();

        var options = AppOptionsConfiguration.Load(config);

        Assert.Equal(12, options.SessionExpiryHours);
        Assert.Equal(16, options.ChangelogStallHours);
        Assert.True(string.IsNullOrWhiteSpace(options.AlertWebhookUrl));
        Assert.True(string.IsNullOrWhiteSpace(options.DeadmanPingUrl));
        Assert.False(options.TranslateEnums);
    }
}
