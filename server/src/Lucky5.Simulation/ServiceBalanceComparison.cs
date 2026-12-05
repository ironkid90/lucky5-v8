using Lucky5.Application.Contracts;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;

internal static class ServiceBalanceComparison
{
    internal static async Task RunAsync(int rounds)
    {
        if (rounds < 1) throw new ArgumentOutOfRangeException(nameof(rounds));
        Console.WriteLine("Profile,Strategy,HandsPerSeed,Seeds,Stake,Base,Jackpot,DoubleUpDelta,Outstanding,Rtp,Seed95HalfWidth,Closes,MeanSessionHands");
        foreach (var tier in new[] { 2500m, 5000m, 10000m })
        foreach (var fixedLimit in new[] { false, true })
        foreach (var attempts in new[] { 0, 1, 3 })
        {
            var runs = new List<Run>();
            foreach (var seed in new[] { 101, 211, 349, 457, 571 })
                runs.Add(await SampleAsync(tier, fixedLimit, attempts, rounds, seed));
            var values = runs.Select(run => (double)(run.Paid / run.Stake)).ToArray();
            var mean = values.Average();
            var uncertainty = 2.776 * Math.Sqrt(values.Sum(value => Math.Pow(value - mean, 2)) / (values.Length - 1) / values.Length);
            var closes = runs.Sum(run => run.Closes);
            var sessions = runs.Sum(run => run.Sessions);
            Console.WriteLine(FormattableString.Invariant(
                $"{tier}-{(fixedLimit ? "40M" : "tier")},guess-{attempts},{rounds},{values.Length},{runs.Sum(run => run.Stake)},{runs.Sum(run => run.Base)},{runs.Sum(run => run.Jackpot)},{runs.Sum(run => run.DoubleUp)},{runs.Sum(run => run.Pending)},{mean:F5},{uncertainty:F5},{closes},{(double)(rounds * values.Length) / sessions:F1}"));
        }
    }

    private static async Task<Run> SampleAsync(decimal tier, bool fixedLimit, int attempts, int rounds, int seed)
    {
        var state = new InMemoryDataStore();
        var user = new User { Username = "balance-fixture", IsOtpVerified = true };
        var machine = new Machine
        {
            Id = 5, Name = "Balance fixture", GameId = 1, MinBet = tier, MaxBet = tier * 2m,
            CloseThresholdOverride = fixedLimit ? 40_000_000m : null
        };
        state.Machines[machine.Id] = machine;
        var storage = new InMemoryDataStoreAdapter(state);
        var game = new GameService(storage, new SeedSequence(seed), new InMemoryMachineStateCache(new()), new SpectatorTracker());
        await storage.CreateUserAsync(user);
        var profile = new MemberProfile { UserId = user.Id, Username = user.Username, WalletBalance = 1_000_000_000m };
        await storage.CreateProfileAsync(profile);
        var ct = CancellationToken.None;

        int closes = 0, sessions = 0;
        for (var index = 0; index < rounds; index++)
        {
            var session = await game.GetMachineSessionAsync(user.Id, machine.Id, ct);
            if (session.IsMachineClosed || session.MachineCredits == 0m)
            {
                if (session.IsMachineClosed)
                {
                    closes++;
                    await game.CashOutAsync(user.Id, machine.Id, ct, bypassRules: true);
                }
                // Refill only after a close or exhaustion.
                await game.CashInAsync(user.Id, machine.Id, 200_000m, ct);
                sessions++;
                session = await game.GetMachineSessionAsync(user.Id, machine.Id, ct);
            }
            var deal = await game.DealAsync(user.Id, new DealRequest(machine.Id, Math.Min(tier, session.MachineCredits)), ct);
            var draw = await game.DrawAsync(user.Id, new DrawRequest(deal.RoundId, deal.AdvisedHolds ?? []), ct);
            if (draw.WinAmount <= 0m) continue;

            if (attempts > 0)
            {
                var gamble = await game.StartDoubleUpAsync(user.Id, deal.RoundId, ct);
                for (var step = 0; step < attempts && gamble.Status is "Started" or "Win"; step++)
                {
                    var rank = Lucky5.Domain.Game.CleanRoom.CleanRoomCard.FromCode(gamble.DealerCard!.Code!).Rank;
                    gamble = await game.GuessDoubleUpAsync(user.Id, deal.RoundId, rank >= 8 ? "Small" : "Big", ct);
                }
            }
            await game.CashoutDoubleUpAsync(user.Id, deal.RoundId, ct);
        }

        if ((await game.GetMachineSessionAsync(user.Id, machine.Id, ct)).IsMachineClosed) closes++;
        var ledger = state.WalletLedger.Where(entry => entry.UserId == user.Id).ToArray();
        var stake = -ledger.Where(entry => entry.Type is "Bet" or "DrawBet").Sum(entry => entry.Amount);
        var paid = ledger.Where(entry => entry.Type is "Cashout" or "TakeHalf" or "DoubleUpCashout").Sum(entry => entry.Amount);
        var hands = state.ActiveRounds.Values.Where(hand => hand.UserId == user.Id).ToArray();
        var original = hands.Sum(hand => hand.OriginalWinAmount);
        var jackpot = hands.Sum(hand => hand.JackpotWinAmount);
        var pending = hands.Sum(hand => hand.OutstandingAward);
        if (hands.Sum(hand => hand.SettledAmount) != paid || pending != 0m || stake <= 0m)
            throw new InvalidOperationException("Production-engine simulation does not reconcile");
        return new Run(stake, original - jackpot, jackpot, paid - original, pending, paid, closes, Math.Max(1, sessions));
    }

    private sealed record Run(decimal Stake, decimal Base, decimal Jackpot, decimal DoubleUp,
        decimal Pending, decimal Paid, int Closes, int Sessions);

    private sealed class SeedSequence(int seed) : IEntropyGenerator
    {
        private readonly Random random = new(seed);
        public ulong CreateSeed(Guid userId, int machineId, decimal betAmount, MachineLedgerState ledger)
            => (ulong)random.NextInt64();
    }
}
