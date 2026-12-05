using Lucky5.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Lucky5.Tests;

public class HostedQaConfigurationTests
{
    private static IConfiguration Build(params (string Key, string Value)[] settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(
            item => item.Key, item => (string?)item.Value)).Build();

    [Fact]
    public void RenderRequiresThreeDistinctGeneratedSecrets()
    {
        Assert.Throws<InvalidOperationException>(() =>
            HostedQaConfiguration.Validate(Build(("RENDER", "true"))));

        var admin = new string('a', 24);
        var tester = new string('t', 24);
        var key = new string('k', 48);
        var config = Build(("RENDER", "true"), ("HostedQa:AdminPassword", admin),
            ("HostedQa:TesterPassword", tester), ("JWT:SIGNING_KEY", key));
        HostedQaConfiguration.Validate(config);
        Assert.Equal(tester, HostedQaConfiguration.SeedPassword(config, "HostedQa:TesterPassword", "local"));
        Assert.Throws<InvalidOperationException>(() => HostedQaConfiguration.Validate(
            Build(("RENDER", "true"), ("HostedQa:AdminPassword", admin),
                ("HostedQa:TesterPassword", admin), ("JWT:SIGNING_KEY", key))));
    }

    [Fact]
    public void LocalDefaultsRemainAvailableWithoutHostedMode()
    {
        var config = Build();
        HostedQaConfiguration.Validate(config);
        Assert.Equal("local", HostedQaConfiguration.SeedPassword(config, "HostedQa:TesterPassword", "local"));
    }
}
