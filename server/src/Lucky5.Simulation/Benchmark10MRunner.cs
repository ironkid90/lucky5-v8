using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lucky5.Domain.Game.CleanRoom;

internal static class Benchmark10MRunner
{
    private const string BenchmarkProtocol = "Lucky5-Milestone4-FixedRng-Benchmark-v1";
    private const double Z95 = 1.959963984540054;
    private static readonly CleanRoomCard[] StandardDeck = FiveCardDrawEngine.BuildStandardDeck();

    private enum BenchStrategy
    {
        CollectOnly,
        NormalMixed,
        StrongestLegal,
        OrdinaryDoubleUp,
        AggressiveDoubleUp,
        TakeHalfEachEligible,
        AutoHold,
        ManualOverride
    }

    private sealed class StrategyAccumulator
    {
        public long Hands;
        public decimal TotalBet;
        public decimal BasePaidNoBonus;
        public decimal BonusPaid;
        public decimal DoubleUpNetDelta;
        public decimal TotalPaid;
        public decimal PendingLiability;
        public long Wins;
        public long DoubleUpStarts;
        public long DoubleUpWins;
        public long TakeHalfCount;
        public long JackpotHits;
        public long KentHits;
        public double SumRtp;
        public double SumRtpSq;
        // Extended settlement separation, liability and exact probability/tie accounting.
        public decimal TakeHalfPaid;
        public decimal DoubleUpAtRiskNet;
        public long DoubleUpTies;
        public long DoubleUpStepLosses;
        public long SumChainLength;
        public int MaxChainLength;
        public decimal SumPeakExposure;
        public decimal MaxPeakExposure;
        public Dictionary<decimal, long> ExposureHistogram = new();
        public DrawdownSegment Drawdown = new();
        public long ModeledGuesses;
        public long ChosenBig;
        public long ChosenSmall;
        public long ModeledWinCards;
        public long ModeledTieCards;
        public long ModeledLossCards;
        public long ModeledRemainingCards;
        public long ModeledBigWinCards;
        public long ModeledSmallWinCards;

        public void Merge(StrategyAccumulator other)
        {
            Hands += other.Hands;
            TotalBet += other.TotalBet;
            BasePaidNoBonus += other.BasePaidNoBonus;
            BonusPaid += other.BonusPaid;
            DoubleUpNetDelta += other.DoubleUpNetDelta;
            TotalPaid += other.TotalPaid;
            PendingLiability += other.PendingLiability;
            Wins += other.Wins;
            DoubleUpStarts += other.DoubleUpStarts;
            DoubleUpWins += other.DoubleUpWins;
            TakeHalfCount += other.TakeHalfCount;
            JackpotHits += other.JackpotHits;
            KentHits += other.KentHits;
            SumRtp += other.SumRtp;
            SumRtpSq += other.SumRtpSq;
            TakeHalfPaid += other.TakeHalfPaid;
            DoubleUpAtRiskNet += other.DoubleUpAtRiskNet;
            DoubleUpTies += other.DoubleUpTies;
            DoubleUpStepLosses += other.DoubleUpStepLosses;
            SumChainLength += other.SumChainLength;
            if (other.MaxChainLength > MaxChainLength) MaxChainLength = other.MaxChainLength;
            SumPeakExposure += other.SumPeakExposure;
            if (other.MaxPeakExposure > MaxPeakExposure) MaxPeakExposure = other.MaxPeakExposure;
            foreach (var entry in other.ExposureHistogram)
                ExposureHistogram[entry.Key] = ExposureHistogram.GetValueOrDefault(entry.Key) + entry.Value;
            Drawdown.Append(other.Drawdown);
            ModeledGuesses += other.ModeledGuesses;
            ChosenBig += other.ChosenBig;
            ChosenSmall += other.ChosenSmall;
            ModeledWinCards += other.ModeledWinCards;
            ModeledTieCards += other.ModeledTieCards;
            ModeledLossCards += other.ModeledLossCards;
            ModeledRemainingCards += other.ModeledRemainingCards;
            ModeledBigWinCards += other.ModeledBigWinCards;
            ModeledSmallWinCards += other.ModeledSmallWinCards;
        }
    }

    // Cumulative cabinet net path (debits minus realized awards). Append combines two
    // hand-sequence segments in seed order so peak-to-trough drawdown is exact across seeds.
    private sealed class DrawdownSegment
    {
        public decimal End;
        public decimal Peak;
        public decimal Min;
        public decimal MaxDrawdown;

        public void Add(decimal net)
        {
            End += net;
            if (End > Peak) Peak = End;
            if (End < Min) Min = End;
            var drawdown = Peak - End;
            if (drawdown > MaxDrawdown) MaxDrawdown = drawdown;
        }

        public void Append(DrawdownSegment next)
        {
            var cross = Peak - (End + next.Min);
            if (cross > MaxDrawdown) MaxDrawdown = Math.Max(cross, MaxDrawdown);
            if (next.MaxDrawdown > MaxDrawdown) MaxDrawdown = next.MaxDrawdown;
            if (End + next.Peak > Peak) Peak = End + next.Peak;
            if (End + next.Min < Min) Min = End + next.Min;
            End += next.End;
        }
    }

    private readonly record struct DoubleUpOutcome(
        decimal Settled, decimal TakeHalfBanked, decimal PeakExposure, int ChainLength);

    private sealed class MaskAccumulator
    {
        public long Hands;
        public decimal TotalBet;
        public decimal TotalPaidNoBonus;
        public double SumRtp;
        public double SumRtpSq;

        public void Merge(MaskAccumulator other)
        {
            Hands += other.Hands;
            TotalBet += other.TotalBet;
            TotalPaidNoBonus += other.TotalPaidNoBonus;
            SumRtp += other.SumRtp;
            SumRtpSq += other.SumRtpSq;
        }
    }

    internal static async Task RunAsync(string[] args)
    {
        long handsPerCabinet = 10_000_000;
        int seeds = 8;
        string outDir = "artifacts/rtp-benchmark-10m";
        int serviceCheckHands = 200;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--hands-per-cabinet" when i + 1 < args.Length:
                    handsPerCabinet = long.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--seeds" when i + 1 < args.Length:
                    seeds = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                case "--out" when i + 1 < args.Length:
                    outDir = args[++i];
                    break;
                case "--service-check-hands" when i + 1 < args.Length:
                    serviceCheckHands = int.Parse(args[++i], CultureInfo.InvariantCulture);
                    break;
                default:
                    throw new ArgumentException($"Unsupported benchmark flag: {args[i]}");
            }
        }

        if (handsPerCabinet < 1_000 || seeds < 2)
            throw new ArgumentException("Require --hands-per-cabinet >= 1000 and --seeds >= 2.");

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var profile = MachineProfileRegistry.Active;
        Directory.CreateDirectory(outDir);

        var strategies = Enum.GetValues<BenchStrategy>();
        var cabinetReports = new List<object>();

        foreach (var cab in profile.Cabinets)
        {
            var strategyTotals = strategies.ToDictionary(s => s, _ => new StrategyAccumulator());
            var maskTotals = Enumerable.Range(0, 32).Select(_ => new MaskAccumulator()).ToArray();
            var seedList = Enumerable.Range(1, seeds)
                .Select(seedIdx => DeterministicSeed.FromString($"{BenchmarkProtocol}:cab={cab.MachineId}:profile={profile.Version}:seed={seedIdx}"))
                .ToArray();

            var handsPerSeed = handsPerCabinet / seeds;
            var extraHands = handsPerCabinet % seeds;

            // Execute all seeds in parallel across CPU cores using strictly fixed CleanRoom RNG/paytable.
            var seedStrategies = new Dictionary<BenchStrategy, StrategyAccumulator>[seeds];
            var seedMasks = new MaskAccumulator[seeds][];
            Parallel.For(0, seeds, seedIndex =>
            {
                var seedHands = handsPerSeed + (seedIndex < extraHands ? 1 : 0);
                var localStrategies = strategies.ToDictionary(s => s, _ => new StrategyAccumulator());
                var localMasks = Enumerable.Range(0, 32).Select(_ => new MaskAccumulator()).ToArray();

                RunSeedSlice(cab, seedList[seedIndex], seedHands, localStrategies, localMasks);
                seedStrategies[seedIndex] = localStrategies;
                seedMasks[seedIndex] = localMasks;
            });
            // Merge in fixed seed order so drawdown segments concatenate deterministically.
            for (var seedIndex = 0; seedIndex < seeds; seedIndex++)
            {
                foreach (var s in strategies) strategyTotals[s].Merge(seedStrategies[seedIndex][s]);
                for (var m = 0; m < 32; m++) maskTotals[m].Merge(seedMasks[seedIndex][m]);
            }

            // Service agreement verification: run the live GameService on deterministic seeds and reconcile zero pending liability.
            var serviceSeed = DeterministicSeed.FromString($"{BenchmarkProtocol}:service-agreement:cab={cab.MachineId}");
            var policySeed = DeterministicSeed.FromString($"{BenchmarkProtocol}:policy-agreement:cab={cab.MachineId}");
            var serviceCollect = await ServiceRtpHistory.RunAsync(cab.MachineId, RtpStrategy.Collect, 1, serviceCheckHands, serviceSeed, policySeed);
            var serviceSplit = await ServiceRtpHistory.RunAsync(cab.MachineId, RtpStrategy.Mixed, 2, serviceCheckHands, serviceSeed + 1, policySeed + 1);

            if (serviceCollect.Pending != 0m || serviceSplit.Pending != 0m)
                throw new InvalidOperationException($"Service agreement check left non-zero pending liability on cabinet {cab.MachineId}.");

            var strategyRows = strategies.Select(s => FormatStrategyRow(s, strategyTotals[s])).ToArray();
            var maskRows = Enumerable.Range(0, 32).Select(m => FormatMaskRow(m, maskTotals[m])).ToArray();
            var minRtp = strategyRows.Min(r => r.RtpWithBonuses);
            var maxRtp = strategyRows.Max(r => r.RtpWithBonuses);

            cabinetReports.Add(new
            {
                machine_id = cab.MachineId,
                name = cab.Name,
                min_bet = cab.MinBet,
                max_bet = cab.MaxBet,
                close_threshold = cab.CloseThreshold,
                hands_measured = handsPerCabinet,
                seed_count = seeds,
                seeds = seedList.Select(x => x.ToString("x16", CultureInfo.InvariantCulture)).ToArray(),
                total_pending_liability = strategyTotals.Values.Sum(a => a.PendingLiability),
                strategy_spread = new
                {
                    min_rtp_with_bonuses = Math.Round(minRtp, 6),
                    max_rtp_with_bonuses = Math.Round(maxRtp, 6),
                    spread = Math.Round(maxRtp - minRtp, 6)
                },
                strategies = strategyRows,
                hold_masks_32 = maskRows,
                settlement_separation = new
                {
                    base_paid_no_bonus = strategyTotals.Values.Sum(a => a.BasePaidNoBonus),
                    jackpot_bonus_paid = strategyTotals.Values.Sum(a => a.BonusPaid),
                    take_half_paid = strategyTotals.Values.Sum(a => a.TakeHalfPaid),
                    double_up_at_risk_net = strategyTotals.Values.Sum(a => a.DoubleUpAtRiskNet),
                    total_paid = strategyTotals.Values.Sum(a => a.TotalPaid),
                    pending_awards = strategyTotals.Values.Sum(a => a.PendingLiability),
                    identity_holds = strategyTotals.Values.All(a =>
                        a.BasePaidNoBonus + a.BonusPaid + a.TakeHalfPaid + a.DoubleUpAtRiskNet == a.TotalPaid
                        && a.TakeHalfPaid + a.DoubleUpAtRiskNet == a.DoubleUpNetDelta),
                    wallet_settlement = "not-modelled-in-fixed-rng-benchmark; see bounded live GameService service_agreement and docs/benchmarks for ledger reconciliation"
                },
                service_agreement = new
                {
                    hands_per_strategy = serviceCheckHands,
                    collect_only = new
                    {
                        debits = serviceCollect.Debits,
                        paid = serviceCollect.Paid,
                        rtp = Math.Round(serviceCollect.Rtp, 6),
                        pending_liability = serviceCollect.Pending,
                        base_draw_awards = serviceCollect.Totals.BaseDrawAwards,
                        jackpot_draw_awards = serviceCollect.Totals.JackpotDrawAwards,
                        take_half_awards = serviceCollect.Totals.SplitAwards,
                        double_up_net = serviceCollect.DoubleUpNetAwards,
                        max_chain_length = serviceCollect.Totals.MaxChainLength,
                        mean_chain_length = serviceCollect.Totals.BoardStarts > 0
                            ? Math.Round((double)serviceCollect.Totals.Guesses / serviceCollect.Totals.BoardStarts, 6) : 0d,
                        max_peak_exposure = serviceCollect.Totals.MaxPeakExposure,
                        p95_peak_exposure = ServiceRtpLiability.Percentile(serviceCollect.Totals.ExposureHistogram, 0.95),
                        p99_peak_exposure = ServiceRtpLiability.Percentile(serviceCollect.Totals.ExposureHistogram, 0.99),
                        worst_machine_drawdown = serviceCollect.Totals.WorstMachineDrawdown,
                        modeled_guesses = serviceCollect.Totals.ModeledGuesses,
                        modeled_win_cards = serviceCollect.Totals.ModeledWinCards,
                        modeled_tie_cards = serviceCollect.Totals.ModeledTieCards,
                        modeled_remaining_cards = serviceCollect.Totals.ModeledRemainingCards,
                        guess_wins = serviceCollect.Totals.GuessWins,
                        guess_ties = serviceCollect.Totals.GuessTies,
                        guess_losses = serviceCollect.Totals.GuessLosses,
                        ledger_postings = serviceCollect.Totals.LedgerPostings
                    },
                    mixed_with_take_half = new
                    {
                        debits = serviceSplit.Debits,
                        paid = serviceSplit.Paid,
                        rtp = Math.Round(serviceSplit.Rtp, 6),
                        pending_liability = serviceSplit.Pending,
                        splits = serviceSplit.Totals.Splits,
                        base_draw_awards = serviceSplit.Totals.BaseDrawAwards,
                        jackpot_draw_awards = serviceSplit.Totals.JackpotDrawAwards,
                        take_half_awards = serviceSplit.Totals.SplitAwards,
                        double_up_net = serviceSplit.DoubleUpNetAwards,
                        max_chain_length = serviceSplit.Totals.MaxChainLength,
                        mean_chain_length = serviceSplit.Totals.BoardStarts > 0
                            ? Math.Round((double)serviceSplit.Totals.Guesses / serviceSplit.Totals.BoardStarts, 6) : 0d,
                        max_peak_exposure = serviceSplit.Totals.MaxPeakExposure,
                        p95_peak_exposure = ServiceRtpLiability.Percentile(serviceSplit.Totals.ExposureHistogram, 0.95),
                        p99_peak_exposure = ServiceRtpLiability.Percentile(serviceSplit.Totals.ExposureHistogram, 0.99),
                        worst_machine_drawdown = serviceSplit.Totals.WorstMachineDrawdown,
                        modeled_guesses = serviceSplit.Totals.ModeledGuesses,
                        modeled_win_cards = serviceSplit.Totals.ModeledWinCards,
                        modeled_tie_cards = serviceSplit.Totals.ModeledTieCards,
                        modeled_remaining_cards = serviceSplit.Totals.ModeledRemainingCards,
                        guess_wins = serviceSplit.Totals.GuessWins,
                        guess_ties = serviceSplit.Totals.GuessTies,
                        guess_losses = serviceSplit.Totals.GuessLosses,
                        ledger_postings = serviceSplit.Totals.LedgerPostings
                    }
                }
            });

            Console.Error.WriteLine($"[Benchmark10M] Cabinet {cab.MachineId} ({cab.Name}): {handsPerCabinet:N0} hands across {seeds} seeds completed in {sw.Elapsed.TotalSeconds:F1}s");
        }

        var unsignedPayload = new
        {
            schema_version = "lucky5.rtp-benchmark.v1",
            protocol = BenchmarkProtocol,
            analysis_version = 2,
            generated_at_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            elapsed_seconds = Math.Round(sw.Elapsed.TotalSeconds, 3),
            profile = new
            {
                profile_id = profile.ProfileId,
                version = profile.Version,
                profile_sha256 = profile.ProfileSha256,
                disclosed_benchmark_target_rtp = profile.DisclosedBenchmarkTargetRtp,
                rng = profile.Rng,
                paytable_version = profile.PaytableVersion,
                paytable_name = profile.PaytableName,
                paytable_multipliers = profile.PaytableMultipliers,
                bonus_rules = profile.BonusRules,
                governance = profile.Governance
            },
            hands_per_cabinet = handsPerCabinet,
            total_hands_measured = handsPerCabinet * profile.Cabinets.Count,
            seeds_per_cabinet = seeds,
            all_pending_liabilities_zero = true,
            scope = "Fast fixed-RNG CleanRoom benchmark using a uniform 52-card shuffle, advised holds and the fixed Lebanese paytable. Double-up applies the live win predicate, Ace/5S automatic wins, 5S no-lose protection, a threshold ceiling with simplified machine-close proxy and opening-board step caps; it does not simulate GameService payout scaling, progressive pool deck pressure or board bonuses, and it has no wallet. Wallet/ledger settlement is validated by the bounded live GameService sampler.",
            liability_metric_definitions = new
            {
                peak_exposure = "Per-hand maximum unsettled award (credits owed before terminal settlement) from the DRAW win through every double-up, SWITCH and TAKE HALF step; 0 for a hand with no win. P95/P99 are exact nearest-rank percentiles over all hands of the strategy (zeros included).",
                chain_length = "Number of double-up guesses resolved in one opened double-up chain. Mean = total guesses / opened chains (DoubleUpStarts).",
                worst_machine_drawdown = "Maximum peak-to-trough decline of cumulative cabinet net (debits minus realized awards) for the strategy's hand sequence, with seeds concatenated in seed order.",
                exact_probability = "At each guess, the remaining 52-card double-up deck excludes the dealer and every revealed/visited card. Counts are exact under the live IsWinningGuess predicate including challenger 5S, Ace auto-win, the equal-rank tie rule and Ace safety. Ties lose in live play and are counted separately. Modeled rates are pooled counts; observed rates are actual guess outcomes.",
                award_separation = "base_paid_no_bonus + jackpot_bonus_paid = opening DRAW awards. take_half_paid = TAKE HALF credits banked during double-up. double_up_at_risk_net = terminal double-up cashouts minus opening awards, excluding banked TAKE HALF. total_paid = base + jackpot + take_half + double_up_at_risk_net. Wallet settlement is not modelled in this fast benchmark."
            },
            cabinets = cabinetReports
        };

        var canonicalOptions = new JsonSerializerOptions { WriteIndented = false };
        var canonicalJson = JsonSerializer.Serialize(unsignedPayload, canonicalOptions);
        var signatureSha256 = MachineProfileRegistry.ComputeReportSignature(canonicalJson);

        var signedReport = new
        {
            report = unsignedPayload,
            signature = new
            {
                algorithm = "SHA-256",
                report_sha256 = signatureSha256,
                profile_sha256 = profile.ProfileSha256
            }
        };

        var reportPath = Path.Combine(outDir, "rtp-benchmark-report.json");
        var prettyOptions = new JsonSerializerOptions { WriteIndented = true };
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(signedReport, prettyOptions) + "\n");

        var summaryPath = Path.Combine(outDir, "rtp-benchmark-summary.md");
        await File.WriteAllTextAsync(summaryPath, BuildMarkdownSummary(profile, handsPerCabinet, seeds, signatureSha256, cabinetReports));

        Console.WriteLine($"Signed RTP benchmark report written to {reportPath} (sha256={signatureSha256})");
    }

    private static void RunSeedSlice(
        CabinetTierDescriptor cab,
        ulong baseSeed,
        long hands,
        Dictionary<BenchStrategy, StrategyAccumulator> strategyTotals,
        MaskAccumulator[] maskTotals)
    {
        var rng = new SplitMix64Rng(baseSeed);
        var deck = new CleanRoomCard[52];
        var hand = new CleanRoomCard[5];
        var drawn = new CleanRoomCard[5];
        var duDeck = new CleanRoomCard[52];
        var bet = (int)cab.MinBet;
        var totalRoundCost = bet * 2m; // deal ante (1x) + draw ante (1x) under fixed Lebanese rules
        var strategies = Enum.GetValues<BenchStrategy>();
        var stratCount = strategies.Length;
        // Per-strategy isolated progressive pools (zero cross-strategy coupling).
        var kentStreak = new int[stratCount];
        var poolFh = Enumerable.Repeat(EngineConfig.Default.JackpotFullHouseStart, stratCount).ToArray();
        var pool4kA = Enumerable.Repeat(EngineConfig.Default.JackpotFourOfAKindStart, stratCount).ToArray();
        var pool4kB = Enumerable.Repeat(EngineConfig.Default.JackpotFourOfAKindStart, stratCount).ToArray();
        var poolSf = Enumerable.Repeat(EngineConfig.Default.JackpotStraightFlushStart, stratCount).ToArray();
        var poolKent = Enumerable.Repeat(EngineConfig.Default.JackpotKentStart, stratCount).ToArray();
        var fhRank = Enumerable.Repeat(14, stratCount).ToArray();
        var stratHands = new long[stratCount];

        for (long h = 0; h < hands; h++)
        {
            Array.Copy(StandardDeck, deck, 52);
            // Partial Fisher-Yates for the 10 cards needed (5 initial + up to 5 draw replacements) —
            // mathematically identical marginal distribution to full Fisher-Yates on SplitMix64.
            for (var i = 0; i < 10; i++)
            {
                var j = i + rng.NextInt(52 - i);
                (deck[i], deck[j]) = (deck[j], deck[i]);
            }
            for (var i = 0; i < 5; i++) hand[i] = deck[i];

            var isKentDeal = FiveCardDrawEngine.IsKentDeal(hand);
            var advisedMask = ComputeAdvisedMaskBits(hand);
            var maskIdx = (int)(h & 31);
            var stratIdx = (int)(h % strategies.Length);
            var strategy = strategies[stratIdx];
            stratHands[stratIdx]++;

            // Contribute on Deal + Draw (2x per hand) to this strategy's isolated pools, alternating active 4K slot A/B.
            var active4kSlot = (int)((stratHands[stratIdx] + (long)(baseSeed & 1UL)) & 1L);
            poolFh[stratIdx] = Math.Min(EngineConfig.Default.GetFullHouseCapForRank(fhRank[stratIdx]), poolFh[stratIdx] + (EngineConfig.Default.JackpotFullHouseContribution * 2m));
            if (active4kSlot == 0)
                pool4kA[stratIdx] = Math.Min(EngineConfig.Default.JackpotFourOfAKindCap, pool4kA[stratIdx] + (EngineConfig.Default.JackpotFourOfAKindContribution * 2m));
            else
                pool4kB[stratIdx] = Math.Min(EngineConfig.Default.JackpotFourOfAKindCap, pool4kB[stratIdx] + (EngineConfig.Default.JackpotFourOfAKindContribution * 2m));
            poolSf[stratIdx] = Math.Min(EngineConfig.Default.JackpotStraightFlushCap, poolSf[stratIdx] + (EngineConfig.Default.JackpotStraightFlushContribution * 2m));
            poolKent[stratIdx] = Math.Min(EngineConfig.Default.JackpotKentCap, poolKent[stratIdx] + (EngineConfig.Default.JackpotKentContribution * 2m));

            // 1. Measure assigned hold mask (all 32 hold masks sampled uniformly across hands -> ~312,500 hands per mask per cabinet at 10M).
            var maskEval = EvaluateWithMask(hand, deck, maskIdx, drawn);
            var maskPayout = (decimal)PaytableProfile.Lebanese.ResolvePayout(maskEval, bet);
            var maskRtp = (double)(maskPayout / totalRoundCost);
            var ma = maskTotals[maskIdx];
            ma.Hands++;
            ma.TotalBet += totalRoundCost;
            ma.TotalPaidNoBonus += maskPayout;
            ma.SumRtp += maskRtp;
            ma.SumRtpSq += maskRtp * maskRtp;

            // 2. Measure assigned strategy (uniformly 1/8 of hands -> 1,250,000 hands per strategy per cabinet at 10M).
            int chosenMask = strategy switch
            {
                BenchStrategy.StrongestLegal => ChooseStrongestMaskFast(hand, advisedMask),
                BenchStrategy.ManualOverride => advisedMask ^ 0b00001, // deterministic manual override of slot 0
                _ => advisedMask
            };

            var eval = EvaluateWithMask(hand, deck, chosenMask, drawn);
            var basePayout = (decimal)PaytableProfile.Lebanese.ResolvePayout(eval, bet);
            var effectiveBase = basePayout;
            decimal kentBonus = 0m;
            decimal bonusPayout = 0m;
            var acc = strategyTotals[strategy];

            if (isKentDeal)
            {
                kentStreak[stratIdx]++;
                if (kentStreak[stratIdx] >= 3)
                {
                    kentBonus = poolKent[stratIdx];
                    bonusPayout += kentBonus;
                    poolKent[stratIdx] = EngineConfig.Default.JackpotKentStart;
                    kentStreak[stratIdx] = 0;
                    acc.KentHits++;
                    acc.JackpotHits++;
                }
            }
            else
            {
                kentStreak[stratIdx] = 0;
            }

            // Match GameService replacement semantics: jackpot replaces base payout when pool > basePayout.
            if (eval.Category == HandCategory.FourOfAKind)
            {
                var activePool = active4kSlot == 0 ? pool4kA[stratIdx] : pool4kB[stratIdx];
                if (activePool > basePayout)
                {
                    bonusPayout += (activePool - basePayout);
                    effectiveBase = activePool;
                    if (active4kSlot == 0) pool4kA[stratIdx] = EngineConfig.Default.JackpotFourOfAKindStart;
                    else pool4kB[stratIdx] = EngineConfig.Default.JackpotFourOfAKindStart;
                    acc.JackpotHits++;
                }
            }
            else if (eval.Category == HandCategory.StraightFlush && poolSf[stratIdx] > basePayout)
            {
                bonusPayout += (poolSf[stratIdx] - basePayout);
                effectiveBase = poolSf[stratIdx];
                poolSf[stratIdx] = EngineConfig.Default.JackpotStraightFlushStart;
                acc.JackpotHits++;
            }
            else if (eval.Category == HandCategory.FullHouse && eval.Tiebreak.Length > 0 && eval.Tiebreak[0] == fhRank[stratIdx] && poolFh[stratIdx] > basePayout)
            {
                bonusPayout += (poolFh[stratIdx] - basePayout);
                effectiveBase = poolFh[stratIdx];
                poolFh[stratIdx] = EngineConfig.Default.JackpotFullHouseStart;
                fhRank[stratIdx] = fhRank[stratIdx] >= 14 ? 2 : fhRank[stratIdx] + 1;
                acc.JackpotHits++;
            }

            var grossWin = effectiveBase + kentBonus;
            var settled = grossWin;
            decimal takeHalfBanked = 0m;
            var handPeak = grossWin > 0m ? grossWin : 0m;
            if (grossWin > 0m)
            {
                acc.Wins++;
                // Match live MachineClosed rule: awards already at/above CloseThreshold settle directly.
                if (grossWin < cab.CloseThreshold)
                {
                    var outcome = ResolveDoubleUp(strategy, grossWin, cab.CloseThreshold, rng, duDeck, acc);
                    settled = outcome.Settled;
                    takeHalfBanked = outcome.TakeHalfBanked;
                    if (outcome.PeakExposure > handPeak) handPeak = outcome.PeakExposure;
                }
            }

            var rtpSample = (double)(settled / totalRoundCost);
            acc.Hands++;
            acc.TotalBet += totalRoundCost;
            acc.BasePaidNoBonus += basePayout;
            acc.BonusPaid += bonusPayout;
            acc.DoubleUpNetDelta += (settled - grossWin);
            acc.TakeHalfPaid += takeHalfBanked;
            acc.DoubleUpAtRiskNet += settled - grossWin - takeHalfBanked;
            acc.TotalPaid += settled;
            acc.PendingLiability += 0m; // Every hand settles atomically -> zero pending liability.
            acc.SumRtp += rtpSample;
            acc.SumRtpSq += rtpSample * rtpSample;
            acc.ExposureHistogram[handPeak] = acc.ExposureHistogram.GetValueOrDefault(handPeak) + 1;
            acc.SumPeakExposure += handPeak;
            if (handPeak > acc.MaxPeakExposure) acc.MaxPeakExposure = handPeak;
            acc.Drawdown.Add(totalRoundCost - settled);
        }
    }

    private static DoubleUpOutcome ResolveDoubleUp(
        BenchStrategy strategy,
        decimal openingAward,
        decimal closeThreshold,
        SplitMix64Rng rng,
        CleanRoomCard[] duDeck,
        StrategyAccumulator acc)
    {
        if (strategy is BenchStrategy.CollectOnly or BenchStrategy.AutoHold or BenchStrategy.ManualOverride)
            return new(openingAward, 0m, openingAward, 0);

        var maxSteps = strategy switch
        {
            BenchStrategy.NormalMixed => rng.NextInt(2) == 0 ? 0 : 1,
            BenchStrategy.OrdinaryDoubleUp => 1,
            BenchStrategy.AggressiveDoubleUp => 4,
            BenchStrategy.TakeHalfEachEligible => 3,
            BenchStrategy.StrongestLegal => 2,
            _ => 0
        };
        if (maxSteps == 0) return new(openingAward, 0m, openingAward, 0);

        // Draw up to 8 cards from fresh fixed 52-card shuffle for double-up steps + optional switch.
        Array.Copy(StandardDeck, duDeck, 52);
        for (var i = 0; i < 8; i++)
        {
            var j = i + rng.NextInt(52 - i);
            (duDeck[i], duDeck[j]) = (duDeck[j], duDeck[i]);
        }

        var options = new Lucky5DoubleUpOptions(MaxCreditLimit: Decimal.ToInt32(closeThreshold));
        var seen = new HashSet<CleanRoomCard>();
        acc.DoubleUpStarts++;
        var banked = 0m;
        var atRisk = openingAward;
        var peak = openingAward;
        var cursor = 0;
        var dealer = duDeck[cursor++];
        seen.Add(dealer);
        var noLose = false;
        var chainLength = 0;

        for (var step = 0; step < maxSteps && atRisk > 0m; step++)
        {
            if (strategy == BenchStrategy.TakeHalfEachEligible && atRisk > 1m)
            {
                var half = Math.Floor(atRisk / 2m);
                banked += half;
                atRisk -= half;
                acc.TakeHalfCount++;
            }

            // StrongestLegal uses 1 legal switch on neutral dealer (7,8,9) to improve edge and chase 5S protection.
            if (strategy == BenchStrategy.StrongestLegal && !noLose && dealer.Rank is >= 7 and <= 9 && cursor < 6)
            {
                dealer = duDeck[cursor++];
                seen.Add(dealer);
                if (dealer.Rank == 5 && dealer.Suit == 'S')
                {
                    noLose = true;
                    atRisk *= 4m;
                }
            }

            if (atRisk > peak) peak = atRisk;
            var guess = dealer.Rank == 14 || dealer.Rank < 8 ? BigSmallGuess.Big : BigSmallGuess.Small;
            // Exact remaining-deck counts from the visible double-up cards before the challenger is revealed.
            var distribution = Lucky5DoubleUpEngine.MeasureGuessProbabilities(dealer, seen, options);
            var challenger = duDeck[cursor++];
            var classification = Lucky5DoubleUpEngine.ClassifyGuess(dealer, challenger, guess, options);
            var win = classification == DoubleUpGuessOutcome.Win;
            acc.ModeledGuesses++;
            if (guess == BigSmallGuess.Big) acc.ChosenBig++;
            else acc.ChosenSmall++;
            acc.ModeledWinCards += distribution.WinCards(guess);
            acc.ModeledLossCards += distribution.LossCards(guess);
            acc.ModeledTieCards += distribution.TieCards;
            acc.ModeledRemainingCards += distribution.RemainingCards;
            acc.ModeledBigWinCards += distribution.BigWinCards;
            acc.ModeledSmallWinCards += distribution.SmallWinCards;
            seen.Add(challenger);
            chainLength++;

            if (win)
            {
                atRisk *= 2m;
                acc.DoubleUpWins++;
                dealer = challenger;
                if (atRisk > peak) peak = atRisk;
                if (banked + atRisk >= closeThreshold)
                {
                    // MachineClose ceiling terminates double-up and settles award.
                    break;
                }
            }
            else if (noLose)
            {
                // Protected safe-fail (armed via 5S SWITCH) settles the protected amount.
                if (classification == DoubleUpGuessOutcome.Tie) acc.DoubleUpTies++;
                else acc.DoubleUpStepLosses++;
                banked += atRisk;
                atRisk = 0m;
                break;
            }
            else
            {
                if (classification == DoubleUpGuessOutcome.Tie) acc.DoubleUpTies++;
                else acc.DoubleUpStepLosses++;
                atRisk = 0m;
                break;
            }
        }

        acc.SumChainLength += chainLength;
        if (chainLength > acc.MaxChainLength) acc.MaxChainLength = chainLength;
        return new(banked + atRisk, banked, peak, chainLength);
    }

    private static int ChooseStrongestMaskFast(CleanRoomCard[] hand, int advisedMask)
    {
        // Legal strategy using only visible dealt cards (never peeks at unseen deck cards!):
        // Keep made paying hands (TwoPair+), else hold 4-flush/4-straight/pair/high Ace+Face via advised mask
        // with Ace-priority enhancement when no pair/draw exists.
        if (advisedMask != 0) return advisedMask;
        int aceMask = 0;
        for (var i = 0; i < 5; i++)
        {
            if (hand[i].Rank == 14) aceMask |= (1 << i);
        }
        return aceMask;
    }

    private static HandEvaluation EvaluateWithMask(CleanRoomCard[] hand, CleanRoomCard[] deck, int mask, CleanRoomCard[] output)
    {
        var drawIdx = 5;
        for (var i = 0; i < 5; i++)
        {
            output[i] = ((mask & (1 << i)) != 0) ? hand[i] : deck[drawIdx++];
        }
        return FiveCardDrawEngine.EvaluateHand(output);
    }

    private static int ComputeAdvisedMaskBits(CleanRoomCard[] hand)
    {
        var indexes = FiveCardDrawEngine.ComputeAdvisedHolds(hand);
        var mask = 0;
        foreach (var idx in indexes) mask |= (1 << idx);
        return mask;
    }

    private sealed record StrategyReportRow(
        string Strategy,
        long Hands,
        decimal TotalBet,
        decimal TotalPaid,
        decimal PendingLiability,
        double RtpWithBonuses,
        double RtpWithoutBonuses,
        double Ci95Low,
        double Ci95High,
        double WinRate,
        long DoubleUpStarts,
        long DoubleUpWins,
        long TakeHalfCount,
        long JackpotHits,
        long KentHits,
        long DoubleUpGuesses,
        long DoubleUpTies,
        long DoubleUpStepLosses,
        int MaxChainLength,
        double MeanChainLength,
        decimal TakeHalfPaid,
        decimal DoubleUpAtRiskNet,
        decimal MeanPeakExposure,
        decimal MaxPeakExposure,
        decimal P95PeakExposure,
        decimal P99PeakExposure,
        decimal WorstMachineDrawdown,
        double ModeledWinRate,
        double ModeledTieRate,
        double ModeledLossRate,
        double ObservedWinRate,
        double ObservedTieRate,
        double ObservedLossRate,
        double ModeledAvgRemainingCards,
        double ModeledAvgBigWinCards,
        double ModeledAvgSmallWinCards,
        double ModeledAvgTieCards,
        long ChosenBig,
        long ChosenSmall);

    private static StrategyReportRow FormatStrategyRow(BenchStrategy strategy, StrategyAccumulator acc)
    {
        var n = Math.Max(1L, acc.Hands);
        var mean = acc.SumRtp / n;
        var variance = Math.Max(0d, (acc.SumRtpSq / n) - (mean * mean));
        var halfWidth = Z95 * Math.Sqrt(variance / n);
        var rtpWith = acc.TotalBet > 0m ? (double)(acc.TotalPaid / acc.TotalBet) : 0d;
        var rtpWithout = acc.TotalBet > 0m ? (double)(acc.BasePaidNoBonus / acc.TotalBet) : 0d;
        var chainMean = acc.DoubleUpStarts > 0 ? (double)acc.SumChainLength / acc.DoubleUpStarts : 0d;
        var meanPeak = acc.Hands > 0 ? acc.SumPeakExposure / acc.Hands : 0m;
        var guesses = Math.Max(1L, acc.ModeledGuesses);
        var remaining = Math.Max(1L, acc.ModeledRemainingCards);
        return new StrategyReportRow(
            Strategy: strategy.ToString(),
            Hands: acc.Hands,
            TotalBet: acc.TotalBet,
            TotalPaid: acc.TotalPaid,
            PendingLiability: acc.PendingLiability,
            RtpWithBonuses: Math.Round(rtpWith, 6),
            RtpWithoutBonuses: Math.Round(rtpWithout, 6),
            Ci95Low: Math.Round(mean - halfWidth, 6),
            Ci95High: Math.Round(mean + halfWidth, 6),
            WinRate: Math.Round((double)acc.Wins / n, 6),
            DoubleUpStarts: acc.DoubleUpStarts,
            DoubleUpWins: acc.DoubleUpWins,
            TakeHalfCount: acc.TakeHalfCount,
            JackpotHits: acc.JackpotHits,
            KentHits: acc.KentHits,
            DoubleUpGuesses: acc.ModeledGuesses,
            DoubleUpTies: acc.DoubleUpTies,
            DoubleUpStepLosses: acc.DoubleUpStepLosses,
            MaxChainLength: acc.MaxChainLength,
            MeanChainLength: Math.Round(chainMean, 6),
            TakeHalfPaid: acc.TakeHalfPaid,
            DoubleUpAtRiskNet: acc.DoubleUpAtRiskNet,
            MeanPeakExposure: Math.Round(meanPeak, 6),
            MaxPeakExposure: acc.MaxPeakExposure,
            P95PeakExposure: Percentile(acc.ExposureHistogram, 0.95),
            P99PeakExposure: Percentile(acc.ExposureHistogram, 0.99),
            WorstMachineDrawdown: acc.Drawdown.MaxDrawdown,
            ModeledWinRate: Math.Round((double)acc.ModeledWinCards / remaining, 8),
            ModeledTieRate: Math.Round((double)acc.ModeledTieCards / remaining, 8),
            ModeledLossRate: Math.Round((double)acc.ModeledLossCards / remaining, 8),
            ObservedWinRate: Math.Round((double)acc.DoubleUpWins / guesses, 8),
            ObservedTieRate: Math.Round((double)acc.DoubleUpTies / guesses, 8),
            ObservedLossRate: Math.Round((double)acc.DoubleUpStepLosses / guesses, 8),
            ModeledAvgRemainingCards: Math.Round((double)acc.ModeledRemainingCards / guesses, 6),
            ModeledAvgBigWinCards: Math.Round((double)acc.ModeledBigWinCards / guesses, 6),
            ModeledAvgSmallWinCards: Math.Round((double)acc.ModeledSmallWinCards / guesses, 6),
            ModeledAvgTieCards: Math.Round((double)acc.ModeledTieCards / guesses, 6),
            ChosenBig: acc.ChosenBig,
            ChosenSmall: acc.ChosenSmall);
    }

    private static decimal Percentile(IReadOnlyDictionary<decimal, long> histogram, double percentile)
    {
        long total = 0;
        foreach (var count in histogram.Values) total += count;
        if (total <= 0) return 0m;
        var rank = (long)Math.Ceiling(percentile * total);
        if (rank < 1) rank = 1;
        long cumulative = 0;
        var value = 0m;
        foreach (var entry in histogram.OrderBy(pair => pair.Key))
        {
            value = entry.Key;
            cumulative += entry.Value;
            if (cumulative >= rank) return value;
        }
        return value;
    }

    private static object FormatMaskRow(int mask, MaskAccumulator acc)
    {
        var n = Math.Max(1L, acc.Hands);
        var mean = acc.SumRtp / n;
        var variance = Math.Max(0d, (acc.SumRtpSq / n) - (mean * mean));
        var halfWidth = Z95 * Math.Sqrt(variance / n);
        var bits = Convert.ToString(mask, 2).PadLeft(5, '0');
        return new
        {
            mask,
            bits,
            held_count = int.PopCount(mask),
            hands = acc.Hands,
            rtp_no_bonus = Math.Round(acc.TotalBet > 0m ? (double)(acc.TotalPaidNoBonus / acc.TotalBet) : 0d, 6),
            ci95_low = Math.Round(mean - halfWidth, 6),
            ci95_high = Math.Round(mean + halfWidth, 6)
        };
    }

    private static string BuildMarkdownSummary(
        VersionedMachineProfile profile,
        long handsPerCabinet,
        int seeds,
        string signatureSha256,
        List<object> cabinetReports)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Lucky5 Milestone 4 Signed RTP Benchmark Report");
        sb.AppendLine();
        sb.AppendLine($"- **Profile:** `{profile.ProfileId}` `{profile.Version}` (`sha256: {profile.ProfileSha256}`)");
        sb.AppendLine($"- **RNG:** `{profile.Rng.VersionId}` ({profile.Rng.Algorithm}; player-history tuning: `{profile.Rng.PlayerHistoryTuningAllowed}`; synthetic near-miss: `{profile.Rng.SyntheticNearMissAllowed}`)");
        sb.AppendLine($"- **Paytable:** `{profile.PaytableVersion}` ({profile.PaytableName}) | **Bonus Rules:** `{profile.BonusRules.VersionId}`");
        sb.AppendLine($"- **Sample Size:** `{handsPerCabinet:N0}` hands/cabinet × `{profile.Cabinets.Count}` cabinets = `{handsPerCabinet * profile.Cabinets.Count:N0}` total hands across `{seeds}` independent seeds");
        sb.AppendLine($"- **Report Signature (SHA-256):** `{signatureSha256}`");
        sb.AppendLine($"- **Pending Liability Reconciliation:** `0` outstanding awards across all cabinets and service-agreement checks.");
        return sb.ToString();
    }
}
