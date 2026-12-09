using Lucky5.Api.Controllers;
using Lucky5.Application.Contracts;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Data;
using Lucky5.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

if (args is ["--seed-take-half", var player, var machine])
{
    var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("LUCKY5_DATABASE_CONNECTION"));
    if (connection.Host is not ("localhost" or "127.0.0.1" or "::1"))
        throw new ArgumentException("Use a disposable PostgreSQL database on loopback.");
    await using var db = new Lucky5DbContext(new DbContextOptionsBuilder<Lucky5DbContext>().UseNpgsql(connection.ConnectionString).Options);
    db.GameRounds.Add(TakeHalfFixture.CreateRound(Guid.Parse(player), int.Parse(machine)));
    await db.SaveChangesAsync();
    return;
}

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
if (Environment.GetEnvironmentVariable("LUCKY5_BROWSER_TAKE_HALF_FIXTURE") == "1")
{
    var store = factory.Services.GetRequiredService<InMemoryDataStore>();
    var tester = store.Users.Values.Single(user => user.Username == "tester");
    foreach (var machineId in new[] { 1, 2 })
    {
        var round = TakeHalfFixture.CreateRound(tester.Id, machineId);
        store.ActiveRounds[round.RoundId] = round;
    }
}
Console.WriteLine($"Browser fixture available at {client.BaseAddress}");
await Task.Delay(Timeout.InfiniteTimeSpan);

static class TakeHalfFixture
{
    public static GameRound CreateRound(Guid userId, int machineId)
    {
        const ulong seed = 2;
        var hand = FiveCardDrawEngine.ParseCards(["KH", "KD", "4S", "4C", "JS"]);
        var cards = hand.Select(card => card.ToLegacyPokerCard()).ToList();
        return new GameRound
        {
            UserId = userId, MachineId = machineId, BetAmount = 2500m, RoundEntropySeed = seed,
            InitialCards = cards, FinalCards = cards, HandRank = "Two Pair", IsCompleted = true,
            CleanRoomState = FiveCardDrawState.Create(seed, FiveCardDrawEngine.BuildStandardDeck(), hand)
                with { Phase = RoundPhase.Drawn, State = RoundState.Evaluate },
            WinAmount = 101m, OriginalWinAmount = 101m
        };
    }
}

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
