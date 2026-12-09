using System.Globalization;
using Lucky5.Domain.Game.CleanRoom;
using static ServiceRtpHistory;

internal static class ServiceRtpReviewFixtures
{
    internal static void Run()
    {
        CheckOptions();
        CheckIntervals();
        CheckIncompleteCases();
        CheckHypotheticalGuesses();
    }

    private static void CheckOptions()
    {
        Require(Parse("pilot") is { Hands: 250, Histories: 5, SamplingPlan: "frozen-v1-reproduction" }, "Default pilot protocol");
        Require(Parse("holdout") is { Hands: 500, Histories: 50, SamplingPlan: "frozen-v1-reproduction" }, "Default holdout protocol");
        Require(Parse("pilot", "--hands", "250", "--histories", "5").SamplingPlan == "frozen-v1-reproduction", "Explicit pilot defaults");
        Require(Parse("pilot", "--hands", "1") is { Hands: 1, SamplingPlan: "exploratory" }, "Pilot exploratory duration");
        Require(Parse("holdout", "--histories", "51", "--hands", "10000") is { Histories: 51, Hands: 10000, SamplingPlan: "exploratory" },
            "Expanded holdout classification");
        Require(Parse("holdout", "--histories", "10000").Histories == 10000, "Maximum holdout histories");
        Require(Parse("holdout", "--strategies", "collect").SamplingPlan == "exploratory", "Selected policies are exploratory");
        Require(Parse("pilot", "--cabinet-profile", "historical-40m") is { CloseThresholdOverride: 40_000_000m, SamplingPlan: "exploratory" },
            "Historical threshold is separately labeled");
        Require(Parse("pilot", "--cabinet-profile", "tiered").CloseThresholdOverride is null, "Tiered profile has no override");
        Reject("pilot", "--histories", "4");
        Reject("pilot", "--histories", "6");
        Reject("holdout", "--histories", "49");
        Reject("holdout", "--histories", "10001");
        foreach (var phase in new[] { "pilot", "holdout" })
        {
            Reject(phase, "--hands", "0");
            Reject(phase, "--hands", "10001");
            Reject(phase, "--cabinet-profile", "40m");
        }
        Console.WriteLine("CLI: declared defaults, exploratory overrides, and boundaries for both phases passed.");

        static void Reject(string phase, params string[] args)
        {
            try { Parse(phase, args); }
            catch (ArgumentException) { return; }
            throw new InvalidOperationException("Unexpectedly accepted invalid sample options");
        }
    }

    private static ServiceRtpMeasurement.Options Parse(string phase, params string[] args)
        => ServiceRtpMeasurement.Options.Parse(["--phase", phase, "--out", "fixture", .. args]);

    private static void CheckIntervals()
    {
        // scipy.stats.t.ppf(1 - .05 / (2 * family), n - 1), SciPy 1.17.
        (int N, double Nominal, double Paired)[] reference =
        [
            (2, 12.70620473617469, 38.18845929702574),
            (3, 4.302652729749462, 7.648803937915553),
            (5, 2.776445105197793, 3.960786482770184),
            (50, 2.009575237129239, 2.47895303232182),
            (51, 2.008559112100761, 2.477198172724087),
            (10_000, 1.960201263621357, 2.39438275998531)
        ];
        foreach (var (n, nominal, paired) in reference)
        {
            var values = Enumerable.Range(0, n).Select(i => (double)i).ToArray();
            foreach (var (family, expected) in new[] { (1, nominal), (3, paired) })
            {
                var result = ServiceRtpInterval.From(values, family);
                Require(result.DegreesOfFreedom == n - 1 && Math.Abs(result.CriticalValue!.Value - expected) < 1e-9,
                    $"Incorrect Student-t critical value at n={n}, family={family}");
                var expectedHalf = expected * Math.Sqrt((n + 1) / 12d);
                Require(Math.Abs(result.HalfWidth!.Value - expectedHalf) < 1e-8, "Incorrect Student-t interval width");
            }
        }

        Require(ServiceRtpInterval.From([], 1) == default, "An empty case has no estimate");
        Require(ServiceRtpInterval.From([0.8], 3) is { Estimate: 0.8, HalfWidth: null, DegreesOfFreedom: 0, CriticalValue: null },
            "A singleton has an estimate but no Student-t interval");
        Console.WriteLine("Intervals: nominal and simultaneous critical values agree with SciPy for n=2, 3, 5, 50, 51 and 10,000.");
    }

    private static void CheckIncompleteCases()
    {
        RtpHistoryRow[] rows =
        [
            Row(1, RtpStrategy.Collect, 1, 50),
            Row(1, RtpStrategy.Collect, 2, 60),
            Row(1, RtpStrategy.Collect, 3, 70),
            Row(1, RtpStrategy.Collect, 4, 80),
            Row(1, RtpStrategy.Mixed, 5, 900),
            Row(1, RtpStrategy.Mixed, 2, 75),
            Row(1, RtpStrategy.Mixed, 3, 95),
            Row(1, RtpStrategy.Mixed, 4, 900, mismatchedSeed: true),
            Row(2, RtpStrategy.Collect, 1, 50),
            Row(2, RtpStrategy.Mixed, 1, 70)
        ];
        using var csv = new StringWriter(CultureInfo.InvariantCulture);
        var options = Parse("holdout", "--strategies", "collect,mixed");
        ServiceRtpMeasurement.WriteIntervals(csv, options, rows);
        var fields = csv.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(',')).ToArray();
        var paired = fields.Skip(1).Where(row => row[0] == "paired")
            .ToDictionary(row => row[1], row => fields[0].Zip(row).ToDictionary(pair => pair.First, pair => pair.Second));
        Require(paired["1"]["Histories"] == "2" && paired["1"]["DegreesOfFreedom"] == "1"
            && Math.Abs(Number("1", "Estimate") - 0.2) < 1e-12 && Math.Abs(Number("1", "CriticalValue") - 38.18845929702574) < 1e-9,
            "Incomplete pairs must match index and both seeds and retain the family of three");
        Require(paired["2"]["Histories"] == "1" && paired["2"]["HalfWidth"] == "" && paired["2"]["DegreesOfFreedom"] == "0",
            "A singleton pair must have no bounds");
        Require(paired["3"]["Histories"] == "0" && paired["3"]["Estimate"] == "" && paired["3"]["DegreesOfFreedom"] == "",
            "An absent cabinet must have no estimate");
        Require(paired.Values.All(row => row["Precision"] == "inconclusive-incomplete" && row["ExpectedHistories"] == "50"),
            "Incomplete cases must be labeled");
        Console.WriteLine("Incomplete cases: only exact matched seeds count, and empty and singleton intervals have no bounds.");

        double Number(string cabinet, string field) => double.Parse(paired[cabinet][field], CultureInfo.InvariantCulture);

        static RtpHistoryRow Row(int cabinet, RtpStrategy strategy, int history, int paid, bool mismatchedSeed = false)
        {
            var seed = (ulong)history;
            return new(cabinet, 2500, 11_000_000, strategy, history, seed + (mismatchedSeed ? 500UL : 0), seed + 100,
                500, new RtpTotals { DealDebits = 100, DirectAwards = paid }, 0, 0, 0, [], []);
        }
    }

    private static void CheckHypotheticalGuesses()
    {
        var deck = FiveCardDrawEngine.BuildStandardDeck();
        var options = new Lucky5DoubleUpOptions(AceCountsHiOrLo: EngineConfig.Default.ResolvedSpecialRules.AceAutoWinsDoubleUp);
        var checkedGuesses = 0;
        foreach (var dealer in deck)
        foreach (var challenger in deck)
        {
            if (dealer == challenger) continue;
            var hypothetical = Lucky5DoubleUpEngine.CreateSessionFromDeck(0, [dealer, challenger], 2, options: options);
            foreach (var guess in Enum.GetValues<BigSmallGuess>())
            {
                var engineWon = Lucky5DoubleUpEngine.ResolveGuess(hypothetical, guess).Outcome == Lucky5DoubleUpOutcome.Win;
                Require(ServiceRtpPolicy.HypotheticalWin(dealer, challenger, guess) == engineWon,
                    $"Visible rule disagrees with CleanRoom for {dealer}, {challenger}, {guess}");
                checkedGuesses++;
            }
        }

        var eight = CleanRoomCard.FromCode("8H");
        Require(deck.Count(card => card != eight && ServiceRtpPolicy.HypotheticalWin(eight, card, BigSmallGuess.Big)) == 25
            && deck.Count(card => card != eight && ServiceRtpPolicy.HypotheticalWin(eight, card, BigSmallGuess.Small)) == 28,
            "Unexpected standard-deck estimate against 8H");
        Console.WriteLine($"Visible rule: {checkedGuesses} hypothetical dealer/challenger/direction cases match CleanRoom.");
    }
}
