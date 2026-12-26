namespace Lucky5.Tests;

using Lucky5.Domain.Game.CleanRoom;

public static class DoubleUpBucketSteeringTests
{
    public static Task RunAsync(List<string> failures)
    {
        var seed = DeterministicSeed.FromString("double-up-bucket-steering");
        var eightOfHearts = new CleanRoomCard(8, 'H');
        var deck = FiveCardDrawEngine.BuildStandardDeck()
            .Where(card => card != eightOfHearts)
            .Prepend(eightOfHearts)
            .ToArray();

        var forcedLoss = Lucky5DoubleUpEngine.CreateSessionFromDeck(
            seed, deck, openingAmount: 1000,
            steering: new DoubleUpSteeringProfile(DoubleUpBucket.Drain, 0, 10_000, seed));
        var lossResolution = Lucky5DoubleUpEngine.ResolveGuess(forcedLoss, BigSmallGuess.Big);
        Assert(failures,
            "Drain bucket should force a Big loss with a near-miss challenger",
            lossResolution.Outcome == Lucky5DoubleUpOutcome.Lose
                && lossResolution.ChallengerCard.Rank is 7 or 8);
        var swapped = Lucky5DoubleUpEngine.SwapChallenger(forcedLoss, 6);
        var swappedResolution = Lucky5DoubleUpEngine.ResolveGuess(swapped, BigSmallGuess.Big);
        Assert(failures,
            "A swap position should not bypass the bucket outcome",
            swappedResolution.Outcome == Lucky5DoubleUpOutcome.Lose
                && swappedResolution.ChallengerCard.Rank is 7 or 8);

        var forcedWin = Lucky5DoubleUpEngine.CreateSessionFromDeck(
            seed, deck, openingAmount: 1000,
            steering: new DoubleUpSteeringProfile(DoubleUpBucket.Hot, 10_000, 10_000, seed));
        var winResolution = Lucky5DoubleUpEngine.ResolveGuess(forcedWin, BigSmallGuess.Big);
        Assert(failures,
            "Hot bucket should force a Big win with an adjacent-rank near miss",
            winResolution.Outcome == Lucky5DoubleUpOutcome.Win
                && winResolution.ChallengerCard.Rank == 9);

        var nearMissLoss = new DoubleUpSteeringProfile(DoubleUpBucket.Cold, 0, 10_000, seed);
        Assert(failures,
            "Steering roll should be deterministic for the same step",
            nearMissLoss.ShouldForceWin(2) == nearMissLoss.ShouldForceWin(2)
                && nearMissLoss.ShouldNearMiss(2) == nearMissLoss.ShouldNearMiss(2));
        Assert(failures,
            "Steering should respect disabled bucket settings",
            MachinePolicy.BuildDoubleUpSteeringProfile(
                seed, 100, 0m, PolicyDistributionMode.Neutral, null, 5000, 0,
                EngineConfig.Default with { DoubleUpBuckets = new DoubleUpBucketSettings(Enabled: false) }) is null);

        var trapProfile = new DoubleUpSteeringProfile(
            DoubleUpBucket.Hot, 10_000, 0, seed,
            TrapAfterWins: 2, TrapPenaltyBasisPoints: 10_000,
            TrapMaxPenaltyBasisPoints: 10_000, TrapCardBasisPoints: 10_000);
        Assert(failures,
            "Trap schedule should preserve early wins and force a later loss",
            trapProfile.ShouldForceWin(1) && !trapProfile.ShouldForceWin(2)
                && trapProfile.ShouldPreferTrapCard(2));
        var trapSession = Lucky5DoubleUpEngine.CreateSessionFromDeck(
            seed, deck, openingAmount: 1000, steering: trapProfile)
            with { CurrentRoundIndex = 2 };
        var trapBig = Lucky5DoubleUpEngine.ResolveGuess(trapSession, BigSmallGuess.Big);
        var trapSmall = Lucky5DoubleUpEngine.ResolveGuess(trapSession, BigSmallGuess.Small);
        Assert(failures,
            "Post-win trap loss should prefer a losing 2 or King",
            trapBig.Outcome == Lucky5DoubleUpOutcome.Lose && trapBig.ChallengerCard.Rank == 2
                && trapSmall.Outcome == Lucky5DoubleUpOutcome.Lose && trapSmall.ChallengerCard.Rank == 13);

        var extraFiveDeck = MachinePolicy.BuildDoubleUpPlayDeck(
            FiveCardDrawEngine.BuildStandardDeck(), seed, 100, 0m,
            PolicyDistributionMode.Neutral, null, 5000, 0);
        var fiveSpades = extraFiveDeck.Count(card => card.Rank == 5 && card.Suit == 'S');
        Assert(failures,
            "Live double-up deck should contain extra 5♠ beyond the standard copy",
            fiveSpades == 3);

        var jitterConfig = EngineConfig.Default with
        {
            DoubleUpBuckets = new DoubleUpBucketSettings(BucketJitterBasisPoints: 10_000)
        };
        var bucketsSeen = Enumerable.Range(1, 24)
            .Select(index => MachinePolicy.BuildDoubleUpSteeringProfile(
                seed + (ulong)index, 100, 0m, PolicyDistributionMode.Neutral,
                null, 5000, 0, jitterConfig)!.Bucket)
            .Distinct()
            .Count();
        Assert(failures,
            "Bucket jitter should vary the selected bucket across sessions",
            bucketsSeen >= 2);

        var pressured = new MachinePolicyState
        {
            RoundCount = 500, CreditsIn = 1_000_000m, CreditsOut = 2_000_000m,
            TargetRtp = 0.8m, NetSinceLastClose = 0m,
            DoubleUpCreditsOut = 900_000m
        };
        var profile = MachinePolicy.BuildDoubleUpSteeringProfile(
            seed, 100, 0m, PolicyDistributionMode.Neutral, pressured, 5000, 0);
        Assert(failures,
            "Running-hot machine should receive a non-null hidden steering bucket",
            profile is not null
                && profile.WinBasisPoints is 2200 or 3500 or 4800 or 5800 or 7000
                && profile.NearMissBasisPoints == 6500);

        return Task.CompletedTask;
    }

    private static void Assert(List<string> failures, string name, bool condition)
    {
        if (!condition) failures.Add(name);
    }
}
