namespace Lucky5.Infrastructure.Services;

using Microsoft.Extensions.Configuration;

public static class HostedQaConfiguration
{
    public static bool IsEnabled(IConfiguration? config) =>
        string.Equals(config?["RENDER"], "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(config?["HostedQa:Enabled"], "true", StringComparison.OrdinalIgnoreCase);

    public static void Validate(IConfiguration config)
    {
        if (!IsEnabled(config)) return;

        var admin = Require(config, "HostedQa:AdminPassword", 20, 64);
        var tester = Require(config, "HostedQa:TesterPassword", 20, 64);
        var signingKey = Require(config, "JWT:SIGNING_KEY", 43, 256);

        if (admin == tester || admin == signingKey || tester == signingKey)
            throw new InvalidOperationException("Hosted QA credentials must be distinct.");
    }

    public static string SeedPassword(IConfiguration? config, string name, string developmentDefault)
    {
        if (!IsEnabled(config)) return developmentDefault;
        var value = Require(config!, name, 20, 64);
        if (value == developmentDefault)
            throw new InvalidOperationException($"{name} must not use the local demo password.");
        return value;
    }

    private static string Require(IConfiguration config, string name, int minBytes, int maxBytes)
    {
        var value = config[name];
        var size = value is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(value);
        if (string.IsNullOrWhiteSpace(value) || size < minBytes || size > maxBytes)
        {
            throw new InvalidOperationException($"Set a generated hosted QA secret for {name}.");
        }
        return value;
    }
}
