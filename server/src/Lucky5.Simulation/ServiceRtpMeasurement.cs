using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Lucky5.Domain.Game.CleanRoom;

internal static class ServiceRtpMeasurement
{
    private static readonly int[] Cabinets = [1, 2, 3];
    private static readonly (RtpStrategy Treatment, RtpStrategy Control)[] Contrasts =
    [
        (RtpStrategy.Mixed, RtpStrategy.Collect),
        (RtpStrategy.AceSplit, RtpStrategy.Ace),
        (RtpStrategy.AggressiveSplit, RtpStrategy.Aggressive),
        (RtpStrategy.Visible, RtpStrategy.Collect)
    ];
    private const string Protocol = "Lucky5 service RTP v1";
    private const double MaxHalfWidth = 0.03;
    private const int MinEventHistories = 10;

    internal static async Task RunAsync(string[] args)
    {
        if (args is ["--fixtures"])
        {
            ServiceRtpReviewFixtures.Run();
            await ServiceRtpFixtures.RunAsync();
            return;
        }
        var config = Options.Parse(args);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Directory.CreateDirectory(config.Output);
        var files = new[] { "histories.csv", "intervals.csv", "manifest.json" };
        if (files.Any(name => File.Exists(Path.Combine(config.Output, name))))
            throw new ArgumentException("Choose an output directory without existing measurement files.");
        var root = DeterministicSeed.FromString(Protocol + " " + config.Phase);
        var rows = new List<RtpHistoryRow>();
        using (var historyCsv = OpenNew(Path.Combine(config.Output, files[0])))
        {
            historyCsv.WriteLine("Cabinet,MinBet,CloseThreshold,Strategy,History,ServiceSeed,PolicySeed,Hands,Visits,CashIn,CashOut,EndWallet,EndMachine,DealDebits,DrawDebits,PartialDeals,PartialDraws,ZeroDraws,OriginalAwards,SplitAwards,DirectAwards,DoubleUpAwards,SafeFailAwards,BoardCloseAwards,RealizedAwards,Pending,JackpotHits,KentHits,JackpotFaceAwards,PoolGrowth,PoolResets,OpenFullHouse,Open4A,Open4B,OpenStraightFlush,OpenKent,EndFullHouse,End4A,End4B,EndStraightFlush,EndKent,Closes,BoardCloses,Starts,Guesses,Switches,LuckySwitches,SafeFails,Splits,LaterStepSplits,SplitsAtStep0,SplitsAtStep1,SplitsAtStep2,SplitsAtStep3,Losses,HoldOverrides,Rtp");
            foreach (var cabinet in Cabinets)
            {
                foreach (var strategy in config.Strategies)
                {
                    for (var history = 1; history <= config.Histories; history++)
                    {
                        var serviceSeed = Seed(root, "service", cabinet, history);
                        var policySeed = Seed(root, "policy", cabinet, history);
                        try
                        {
                            var row = await ServiceRtpHistory.RunAsync(cabinet, strategy, history, config.Hands, serviceSeed, policySeed,
                                closeThresholdOverride: config.CloseThresholdOverride);
                            rows.Add(row);
                            WriteHistory(historyCsv, row);
                        }
                        catch (InvalidOperationException error)
                        {
                            throw new InvalidOperationException($"Cabinet {cabinet}, {Name(strategy)}, history {history}, service seed {serviceSeed} failed. {error.Message}", error);
                        }
                    }
                    Console.Error.WriteLine($"Cabinet {cabinet}, {Name(strategy)} completed {config.Histories} histories.");
                }
            }
        }
        using (var intervalCsv = OpenNew(Path.Combine(config.Output, files[1])))
            WriteIntervals(intervalCsv, config, rows);
        var manifest = new
        {
            protocol = Protocol, build = typeof(ServiceRtpMeasurement).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            samplingPlan = config.SamplingPlan, policyVersion = 1, analysisVersion = 3,
            cabinetProfile = config.CabinetProfile,
            closeThresholds = rows.GroupBy(row => row.Cabinet).ToDictionary(group => group.Key, group => group.First().CloseThreshold),
            phase = config.Phase, cabinetIds = Cabinets, historiesPerCase = config.Histories,
            handsPerHistory = config.Hands, strategies = config.Strategies.Select(Name).ToArray(),
            seedRoot = root.ToString(CultureInfo.InvariantCulture), seedRule = "Derive(root, purpose + ':' + cabinet, history); purpose is service or policy",
            startingWallet = ServiceRtpHistory.OpeningWallet, visitFunding = ServiceRtpHistory.Funding,
            stopRule = "Settle each hand, cash out closed cabinets, finish after the fixed hand count without adding a refill.",
            estimation = "Mean of independent history ratios. Differences use matched cabinet and seed. Bonferroni across the three cabinets separately for each contrast.",
            targetHalfWidthRtp = MaxHalfWidth, minimumEventHistories = MinEventHistories,
            rows = rows.Count, totalHands = rows.Sum(row => (long)row.Hands), elapsedSeconds = stopwatch.Elapsed.TotalSeconds
        };
        using (var manifestFile = OpenNew(Path.Combine(config.Output, files[2])))
            await manifestFile.WriteLineAsync(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        Console.Error.WriteLine($"Wrote {rows.Count} histories and {manifest.totalHands} reconciled hands to {config.Output}.");
    }

    private static ulong Seed(ulong root, string purpose, int cabinet, int history)
        => DeterministicSeed.Derive(root, FormattableString.Invariant($"{purpose}:{cabinet}"), history);

    private static void WriteHistory(StreamWriter csv, RtpHistoryRow r)
    {
        var t = r.Totals;
        WriteCsv(csv, r.Cabinet, r.MinBet, r.CloseThreshold, Name(r.Strategy), r.History, r.ServiceSeed, r.PolicySeed, r.Hands,
            t.Visits, t.CashIn, t.CashOut, r.EndWallet, r.EndMachine, t.DealDebits, t.DrawDebits, t.PartialDeals, t.PartialDraws,
            t.ZeroDraws, t.OriginalAwards, t.SplitAwards, t.DirectAwards, t.DoubleUpAwards, t.SafeFailAwards,
            t.BoardCloseAwards, r.Paid, r.Pending, t.JackpotHits,
            t.KentHits, t.JackpotFaceAwards, t.PoolGrowth, t.PoolResets,
            r.OpeningPools[0], r.OpeningPools[1], r.OpeningPools[2], r.OpeningPools[3], r.OpeningPools[4],
            r.ClosingPools[0], r.ClosingPools[1], r.ClosingPools[2], r.ClosingPools[3], r.ClosingPools[4],
            t.Closes, t.BoardCloses, t.BoardStarts, t.Guesses, t.Switches, t.LuckySwitches, t.SafeFails, t.Splits,
            t.LaterStepSplits, t.SplitsByStep[0], t.SplitsByStep[1], t.SplitsByStep[2], t.SplitsByStep[3],
            t.Losses, t.ChosenOverrides, r.Rtp);
    }

    internal static void WriteIntervals(TextWriter csv, Options options, IReadOnlyList<RtpHistoryRow> rows)
    {
        csv.WriteLine("Kind,Cabinet,Strategy,Control,Histories,Estimate,HalfWidth,Lower,Upper,PooledRtp,CloseHistoriesForGate,JackpotHistoriesForGate,Precision,RareEventEvidence,ExpectedHistories,DegreesOfFreedom,CriticalValue,SamplingPlan,"
            + "StrategyCloseHistories,ControlCloseHistories,EitherArmCloseHistories,StrategyJackpotHistories,ControlJackpotHistories,EitherArmJackpotHistories");
        var byCabinetAndPolicy = rows.GroupBy(row => (row.Cabinet, row.Strategy))
            .ToDictionary(group => group.Key, group => group.OrderBy(row => row.History).ToArray());
        foreach (var histories in byCabinetAndPolicy.Values)
        {
            ServiceRtpHistory.Require(histories.Select(row => row.History).Distinct().Count() == histories.Length
                && histories.Select(row => row.ServiceSeed).Distinct().Count() == histories.Length
                && histories.Select(row => row.PolicySeed).Distinct().Count() == histories.Length,
                "A cabinet-policy case contains duplicate histories or seeds");
        }

        foreach (var cabinet in Cabinets)
        foreach (var strategy in options.Strategies)
        {
            var histories = Histories(cabinet, strategy);
            var interval = ServiceRtpInterval.From(histories.Select(row => row.Rtp).ToArray(), familySize: 1);
            var closes = histories.Count(row => row.Totals.Closes > 0);
            var jackpots = histories.Count(row => row.Totals.JackpotHits > 0);
            decimal? pooled = histories.Length == 0 ? null : histories.Sum(row => row.Paid) / histories.Sum(row => row.Debits);
            WriteCsv(csv, "rtp", cabinet, Name(strategy), "", histories.Length, interval.Estimate, interval.HalfWidth, interval.Lower, interval.Upper,
                pooled, closes, jackpots, DescribePrecision(options, histories.Length, interval), DescribeRareEvents(closes, jackpots),
                options.Histories, interval.DegreesOfFreedom, interval.CriticalValue, options.SamplingPlan,
                null, null, null, null, null, null);
        }

        foreach (var (treatment, control) in Contrasts)
        {
            if (!options.Strategies.Contains(treatment) || !options.Strategies.Contains(control)) continue;
            foreach (var cabinet in Cabinets)
            {
                var pairs = Histories(cabinet, treatment).Join(Histories(cabinet, control), PairKey, PairKey,
                    (strategy, baseline) => (Strategy: strategy, Control: baseline)).ToArray();
                var interval = ServiceRtpInterval.From(pairs.Select(pair => pair.Strategy.Rtp - pair.Control.Rtp).ToArray(), Cabinets.Length);
                var strategyCloses = pairs.Count(pair => pair.Strategy.Totals.Closes > 0);
                var controlCloses = pairs.Count(pair => pair.Control.Totals.Closes > 0);
                var eitherArmCloses = pairs.Count(pair => pair.Strategy.Totals.Closes > 0 || pair.Control.Totals.Closes > 0);
                var strategyJackpots = pairs.Count(pair => pair.Strategy.Totals.JackpotHits > 0);
                var controlJackpots = pairs.Count(pair => pair.Control.Totals.JackpotHits > 0);
                var eitherArmJackpots = pairs.Count(pair => pair.Strategy.Totals.JackpotHits > 0 || pair.Control.Totals.JackpotHits > 0);
                var closesForGate = Math.Min(strategyCloses, controlCloses);
                var jackpotsForGate = Math.Min(strategyJackpots, controlJackpots);
                WriteCsv(csv, "paired", cabinet, Name(treatment), Name(control), pairs.Length, interval.Estimate, interval.HalfWidth,
                    interval.Lower, interval.Upper, "", closesForGate, jackpotsForGate, DescribePrecision(options, pairs.Length, interval, paired: true),
                    DescribeRareEvents(closesForGate, jackpotsForGate), options.Histories, interval.DegreesOfFreedom, interval.CriticalValue, options.SamplingPlan,
                    strategyCloses, controlCloses, eitherArmCloses, strategyJackpots, controlJackpots, eitherArmJackpots);
            }
        }

        RtpHistoryRow[] Histories(int cabinet, RtpStrategy strategy) => byCabinetAndPolicy.GetValueOrDefault((cabinet, strategy)) ?? [];

        static (int, ulong, ulong) PairKey(RtpHistoryRow row) => (row.History, row.ServiceSeed, row.PolicySeed);
    }

    private static string DescribePrecision(Options options, int count, ServiceRtpInterval interval, bool paired = false)
    {
        if (count != options.Histories || interval.HalfWidth is not double half) return "inconclusive-incomplete";
        if (options.Phase == "pilot") return "pilot-only";
        if (half == 0) return "inconclusive-no-variation";
        if (half > MaxHalfWidth) return "inconclusive-imprecise";
        return paired && interval.Lower <= 0 && interval.Upper >= 0 ? "inconclusive-direction" : "estimated";
    }

    private static string DescribeRareEvents(int closes, int jackpots)
        => closes < MinEventHistories || jackpots < MinEventHistories ? "inconclusive-rare-events" : "events-observed";

    private static void WriteCsv(TextWriter csv, params object?[] fields)
        => csv.WriteLine(string.Join(',', fields.Select(field => Convert.ToString(field, CultureInfo.InvariantCulture))));

    private static StreamWriter OpenNew(string path) => new(new FileStream(path, FileMode.CreateNew));

    private static string Name(RtpStrategy strategy) => strategy switch
    {
        RtpStrategy.AceSplit => "ace-split",
        RtpStrategy.AggressiveSplit => "aggressive-split",
        _ => strategy.ToString().ToLowerInvariant()
    };

    internal sealed record Options(string Phase, int Histories, int Hands, RtpStrategy[] Strategies, string Output, string CabinetProfile)
    {
        private const int PilotHistories = 5;
        private const int PilotHands = 250;
        private const int HoldoutHistories = 50;
        private const int HoldoutHands = 500;

        public decimal? CloseThresholdOverride => CabinetProfile == "historical-40m" ? 40_000_000m : null;
        public string SamplingPlan => CabinetProfile == "tiered" && Strategies.Length == Enum.GetValues<RtpStrategy>().Length
            && (Phase == "pilot" ? Histories == PilotHistories && Hands == PilotHands : Histories == HoldoutHistories && Hands == HoldoutHands)
            ? "frozen-v1-reproduction" : "exploratory";

        public static Options Parse(string[] args)
        {
            const string usage = "Use --measure-service-rtp --phase pilot|holdout --out DIRECTORY [--histories COUNT] [--hands COUNT] [--strategies NAME,...] [--cabinet-profile tiered|historical-40m], or --fixtures.";
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
            {
                if (i + 1 == args.Length || args[i] is not ("--phase" or "--out" or "--histories" or "--hands" or "--strategies" or "--cabinet-profile")
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !tags.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException(usage);
            }
            var phase = tags.GetValueOrDefault("--phase");
            var output = tags.GetValueOrDefault("--out");
            if (phase is not ("pilot" or "holdout") || string.IsNullOrWhiteSpace(output)) throw new ArgumentException(usage);
            var profile = tags.GetValueOrDefault("--cabinet-profile", "tiered");
            if (profile is not ("tiered" or "historical-40m")) throw new ArgumentException(usage);
            var histories = Count("--histories", phase == "pilot" ? PilotHistories : HoldoutHistories);
            var hands = Count("--hands", phase == "pilot" ? PilotHands : HoldoutHands);
            if ((phase == "pilot" && histories != PilotHistories) || (phase == "holdout" && histories < HoldoutHistories))
                throw new ArgumentException("The pilot uses exactly five histories per case and the holdout requires at least 50.");
            var allowed = Enum.GetValues<RtpStrategy>().ToDictionary(Name, StringComparer.Ordinal);
            var strategies = tags.TryGetValue("--strategies", out var list)
                ? list.Split(',').Select(name => allowed.TryGetValue(name, out var id) ? id : throw new ArgumentException($"Unknown strategy '{name}'.")).ToArray()
                : allowed.Values.ToArray();
            if (strategies.Distinct().Count() != strategies.Length) throw new ArgumentException("Select each strategy at most once.");
            return new(phase, histories, hands, strategies, output, profile);

            int Count(string key, int fallback) => !tags.TryGetValue(key, out var raw) ? fallback
                : int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value is >= 1 and <= 10_000
                    ? value : throw new ArgumentException($"{key} must be between 1 and 10,000.");
        }
    }
}
