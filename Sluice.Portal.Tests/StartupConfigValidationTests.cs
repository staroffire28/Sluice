using Microsoft.Extensions.Configuration;
using Sluice.Portal.Configuration;

namespace Sluice.Portal.Tests;

// O6: un EXECUTION_MODE mal escrito convertía un worker en orquestador (jobs duplicados) y
// SESSION_EXPIRY_HOURS=0 daba sesiones ya caducadas (bucle de login). El arranque los rechaza.
public class StartupConfigValidationTests
{
    private static AppOptions LoadWith(string key, string value) =>
        AppOptionsConfiguration.Load(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value })
            .Build());

    [Theory]
    [InlineData("distribuido")]
    [InlineData("monolith")]
    public void An_unknown_execution_mode_stops_startup(string value) =>
        Assert.Throws<InvalidOperationException>(() => LoadWith("EXECUTION_MODE", value));

    [Theory]
    [InlineData("local", false)]
    [InlineData("Distributed", true)]
    [InlineData("", false)]
    public void Local_and_distributed_are_accepted(string value, bool distributed) =>
        Assert.Equal(distributed, LoadWith("EXECUTION_MODE", value).IsDistributed);

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    public void A_session_expiry_below_one_hour_stops_startup(string value) =>
        Assert.Throws<InvalidOperationException>(() => LoadWith("SESSION_EXPIRY_HOURS", value));

    [Theory]
    [InlineData("1", 1)]
    [InlineData("", 12)]
    public void A_session_expiry_of_one_hour_or_more_is_kept(string value, int expected) =>
        Assert.Equal(expected, LoadWith("SESSION_EXPIRY_HOURS", value).SessionExpiryHours);
}
