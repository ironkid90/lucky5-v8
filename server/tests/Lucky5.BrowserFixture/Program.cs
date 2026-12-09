using Lucky5.Api.Controllers;
using Lucky5.Application.Contracts;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

if (args is not [var contentRoot, var requestedPort] || !int.TryParse(requestedPort, out var port))
    throw new ArgumentException("Pass the absolute path of Lucky5.Api and a local test port.");
var apiRoot = Path.GetFullPath(contentRoot);
if (!File.Exists(Path.Combine(apiRoot, "wwwroot", "index.html")))
    throw new ArgumentException("Lucky5.Api must contain the cabinet assets.");
Environment.SetEnvironmentVariable("PORT", port.ToString());
Environment.SetEnvironmentVariable("Server__LoopbackOnly", "true");

await using var factory = new WebApplicationFactory<GameController>().WithWebHostBuilder(web => web
    .UseContentRoot(apiRoot)
    .UseEnvironment("Development")
    .ConfigureTestServices(services =>
    {
        services.RemoveAll<IEntropyGenerator>();
        services.AddSingleton<IEntropyGenerator, FixtureEntropy>();
    }));
factory.UseKestrel();
using var client = factory.CreateClient();
Console.WriteLine($"Browser fixture available at {client.BaseAddress}");
await Task.Delay(Timeout.InfiniteTimeSpan);

sealed class FixtureEntropy : IEntropyGenerator
{
    private static readonly ulong[] AdviceSeeds = [79908, 58800, 11478, 111, 89, 110562, 489219, 2, 111];

    public ulong CreateSeed(Guid userId, int machineId, decimal betAmount, MachineLedgerState ledger)
    {
        if (Environment.GetEnvironmentVariable("LUCKY5_BROWSER_ADVICE_FIXTURE") == "1"
            && machineId == 1 && ledger.RoundCount < AdviceSeeds.Length)
        {
            return AdviceSeeds[ledger.RoundCount];
        }

        return (machineId, betAmount) switch
        {
            (3, 10_000m) => 594UL, // The second VIP hand hits 5S on the first switch.
            (3, _) => 1UL,
            _ => 2UL
        };
    }
}
