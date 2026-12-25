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
