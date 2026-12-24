using System.Globalization;

internal static class ServiceRtpLiability
{
    internal const string Protocol = "Lucky5 service RTP liability/v1";
    internal const int AnalysisVersion = 1;

    private const string HistoryCsvHeader =
        "Cabinet,Strategy,History,Hands,Debits,Paid,Rtp,BaseDrawAwards,JackpotDrawAwards,TakeHalfAwards,DoubleUpNetAwards,TotalPaid,"
        + "DoubleUpChains,Guesses,MaxChainLength,MeanChainLength,MeanPeakExposure,MaxPeakExposure,P95PeakExposure,P99PeakExposure,"
        + "PendingAwards,WorstMachineDrawdown,CashIn,CashOut,EndWallet,EndMachine,LedgerPostings,ModeledGuesses,ChosenBig,ChosenSmall,"
        + "ModeledWinCards,ModeledTieCards,ModeledLossCards,ModeledRemainingCards,ModeledBigWinCards,ModeledSmallWinCards,GuessWins,GuessTies,GuessLosses";

    internal static void WriteHistoryCsv(TextWriter csv, IReadOnlyList<RtpHistoryRow> rows)
    {
        csv.WriteLine(HistoryCsvHeader);
        foreach (var row in rows)
        {
            var t = row.Totals;
            Write(csv, row.Cabinet, ServiceRtpMeasurement.Name(row.Strategy), row.History, row.Hands,
                t.DealDebits + t.DrawDebits, row.Paid, row.Rtp.ToString("G17", CultureInfo.InvariantCulture),
                t.BaseDrawAwards, t.JackpotDrawAwards, t.SplitAwards, row.DoubleUpNetAwards, row.Paid,
                t.BoardStarts, t.Guesses, t.MaxChainLength, Mean(t.Guesses, t.BoardStarts),
                Mean(t.SumPeakExposure, row.Hands), t.MaxPeakExposure,
                Percentile(t.ExposureHistogram, 0.95), Percentile(t.ExposureHistogram, 0.99),
                row.Pending, t.WorstMachineDrawdown, t.CashIn, t.CashOut, row.EndWallet, row.EndMachine, t.LedgerPostings,
                t.ModeledGuesses, t.GuessesBig, t.GuessesSmall, t.ModeledWinCards, t.ModeledTieCards, t.ModeledLossCards,
                t.ModeledRemainingCards, t.ModeledBigWinCards, t.ModeledSmallWinCards, t.GuessWins, t.GuessTies, t.GuessLosses);
        }

        static void Write(TextWriter csv, params object?[] fields)
            => csv.WriteLine(string.Join(',', fields.Select(field => Convert.ToString(field, CultureInfo.InvariantCulture))));
    }

    internal static object BuildReport(IReadOnlyList<RtpHistoryRow> rows, ServiceRtpMeasurement.Options options, string? build)
    {
        var cases = new List<object>();
        foreach (var cabinet in new[] { 1, 2, 3 })
        foreach (var strategy in options.Strategies)
        {
            var histories = rows.Where(row => row.Cabinet == cabinet && row.Strategy == strategy).OrderBy(row => row.History).ToArray();
            if (histories.Length == 0) continue;
            cases.Add(BuildCase(cabinet, strategy, histories));
        }

        return new
        {
            protocol = Protocol,
            analysis_version = AnalysisVersion,
            generated_at_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            build,
            phase = options.Phase,
            cabinet_profile = options.CabinetProfile,
            histories_per_case = options.Histories,
            hands_per_history = options.Hands,
            strategies = options.Strategies.Select(ServiceRtpMeasurement.Name).ToArray(),
            parallel_workers = options.Parallel,
            total_hands = rows.Sum(row => (long)row.Hands),
            scope = "Bounded live GameService validation on three seeded in-memory cabinets. This is not a 30M-hand-per-cabinet service run; see the signed 30M/cabinet fixed-RNG benchmark for large-sample strategy and hold-mask coverage. No 80% RTP policy claim is made.",
            metric_definitions = new
            {
                peak_exposure = "Per-hand maximum unsettled award (credits owed before terminal settlement) observed from the DRAW win through every double-up, SWITCH and TAKE HALF step; 0 for a hand with no win. P95/P99 are exact nearest-rank percentiles over all sampled hands (zeros included).",
                chain_length = "Number of double-up guesses resolved in one opened double-up chain. Mean chain length = total guesses / opened chains (board starts).",
                pending_awards = "Outstanding award across active rounds at the end of each history; every run requires zero.",
                worst_machine_drawdown = "Maximum peak-to-trough decline of cumulative cabinet net (debits minus realized awards) inside one history, using reconciled postings; the case reports the worst (largest) value over its independent histories.",
                exact_probability = "At each guess, modeled_* counts the exact remaining standard 52-card deck (dealer plus every revealed card excluded). session_deck_* counts the exact remaining multiset of the actual engine session deck (cards added or removed by MachinePolicy pressure/recovery decks are preserved; order is never inspected). Both use the live IsWinningGuess predicate including challenger 5S, Ace auto-win, the equal-rank tie rule and the Ace safety setting. A tie is classified separately and resolves as a loss in live play. Rates are pooled ratios of counts; modified_session_deck_guesses counts guesses whose remaining session deck differs from the standard 52-card remaining deck.",
                award_separation = "base_draw_awards + jackpot_draw_awards = opening DRAW awards; jackpot_draw_awards are DRAW awards whose receipt reported JackpotWon > 0 (the DrawResultDto does not split a replaced award into nominal base and premium). double_up_net = TAKE HALF + terminal double-up cashouts - opening DRAW awards on hands that opened a double-up board. total_paid = base_draw_awards + jackpot_draw_awards + double_up_net = TAKE HALF + direct cashouts + double-up cashouts.",
                wallet_settlement = "Each history opens with 1,000,000,000 wallet credits, funds the cabinet only through CashInAsync, and reconciles every WalletLedger entry, round settlement and closing balances. wallet_plus_machine == opening_wallet - debits + paid, pending == 0, and cabinet capital in/out equals debits/paid."
            },
            cases
        };
    }

    private static object BuildCase(int cabinet, RtpStrategy strategy, RtpHistoryRow[] histories)
    {
        decimal debits = 0, paid = 0, baseDraw = 0, jackpotDraw = 0, takeHalf = 0, direct = 0, doubleUpCashout = 0,
            original = 0, cashIn = 0, cashOut = 0, endWallet = 0, endMachine = 0, pending = 0,
            sumPeak = 0, maxPeak = 0, worstDrawdown = 0;
        int hands = 0, chains = 0, guesses = 0, guessWins = 0, guessTies = 0, guessLosses = 0, maxChain = 0;
        int modeledGuesses = 0, chosenBig = 0, chosenSmall = 0;
        long modeledWin = 0, modeledTie = 0, modeledLoss = 0, modeledRemaining = 0, modeledBig = 0, modeledSmall = 0;
        double modeledProbabilitySum = 0;
        int modifiedDeckGuesses = 0;
        long sessionWin = 0, sessionTie = 0, sessionLoss = 0, sessionRemaining = 0, sessionBig = 0, sessionSmall = 0;
        double sessionProbabilitySum = 0;
        long ledgerPostings = 0;
        var histogram = new Dictionary<decimal, long>();

        foreach (var row in histories)
        {
            var t = row.Totals;
            hands += row.Hands;
            debits += row.Debits;
            paid += row.Paid;
            baseDraw += t.BaseDrawAwards;
            jackpotDraw += t.JackpotDrawAwards;
            takeHalf += t.SplitAwards;
            direct += t.DirectAwards;
            doubleUpCashout += t.DoubleUpAwards;
            original += t.OriginalAwards;
            cashIn += t.CashIn;
            cashOut += t.CashOut;
            endWallet += row.EndWallet;
            endMachine += row.EndMachine;
            pending += row.Pending;
            sumPeak += t.SumPeakExposure;
            if (t.MaxPeakExposure > maxPeak) maxPeak = t.MaxPeakExposure;
            if (t.WorstMachineDrawdown > worstDrawdown) worstDrawdown = t.WorstMachineDrawdown;
            chains += t.BoardStarts;
            guesses += t.Guesses;
            guessWins += t.GuessWins;
            guessTies += t.GuessTies;
            guessLosses += t.GuessLosses;
            if (t.MaxChainLength > maxChain) maxChain = t.MaxChainLength;
            modeledGuesses += t.ModeledGuesses;
            chosenBig += t.GuessesBig;
            chosenSmall += t.GuessesSmall;
            modeledWin += t.ModeledWinCards;
            modeledTie += t.ModeledTieCards;
            modeledLoss += t.ModeledLossCards;
            modeledRemaining += t.ModeledRemainingCards;
            modeledBig += t.ModeledBigWinCards;
            modeledSmall += t.ModeledSmallWinCards;
            modeledProbabilitySum += t.ModeledWinProbabilitySum;
            modifiedDeckGuesses += t.ModifiedDeckGuesses;
            sessionWin += t.SessionDeckWinCards;
            sessionTie += t.SessionDeckTieCards;
            sessionLoss += t.SessionDeckLossCards;
            sessionRemaining += t.SessionDeckRemainingCards;
            sessionBig += t.SessionDeckBigWinCards;
            sessionSmall += t.SessionDeckSmallWinCards;
            sessionProbabilitySum += t.SessionDeckWinProbabilitySum;
            ledgerPostings += t.LedgerPostings;
            foreach (var (value, count) in t.ExposureHistogram)
                histogram[value] = histogram.GetValueOrDefault(value) + count;
        }

        var doubleUpNet = takeHalf + doubleUpCashout - (original - direct);
        var walletPlusMachine = endWallet + endMachine;
        var expectedWalletPlusMachine = histories.Length * ServiceRtpHistory.OpeningWallet - debits + paid;
        var settlementIdentity = baseDraw + jackpotDraw + doubleUpNet == paid && takeHalf + direct + doubleUpCashout == paid;
        var walletIdentity = walletPlusMachine == expectedWalletPlusMachine && pending == 0 && histogram.Values.Sum() == hands;
        var modeledWinRate = Ratio(modeledWin, modeledRemaining);
        var modeledTieRate = Ratio(modeledTie, modeledRemaining);
        var modeledLossRate = Ratio(modeledLoss, modeledRemaining);
        var observedWinRate = Ratio(guessWins, modeledGuesses);
        var observedTieRate = Ratio(guessTies, modeledGuesses);
        var observedLossRate = Ratio(guessLosses, modeledGuesses);
        var rtp = debits > 0 ? (double)(paid / debits) : 0d;

        return new
        {
            cabinet,
            strategy = ServiceRtpMeasurement.Name(strategy),
            histories = histories.Length,
            hands,
            debits,
            paid,
            rtp = Math.Round(rtp, 8),
            settlement = new
            {
                base_draw_awards = baseDraw,
                jackpot_draw_awards = jackpotDraw,
                opening_draw_awards = original,
                take_half_awards = takeHalf,
                double_up_net = doubleUpNet,
                double_up_cashout_awards = doubleUpCashout,
                direct_cashout_awards = direct,
                total_paid = paid,
                cash_in = cashIn,
                cash_out = cashOut,
                opening_wallet_per_history = ServiceRtpHistory.OpeningWallet,
                closing_wallet = endWallet,
                closing_machine = endMachine,
                pending_awards = pending,
                ledger_postings = ledgerPostings,
                award_identity_ok = settlementIdentity,
                wallet_plus_machine_identity_ok = walletIdentity,
                wallet_ledger_reconciled = pending == 0 && settlementIdentity && walletIdentity
            },
            double_up = new
            {
                chains,
                guesses,
                guess_wins = guessWins,
                guess_ties = guessTies,
                guess_losses = guessLosses,
                max_chain_length = maxChain,
                mean_chain_length = Math.Round(Mean(guesses, chains), 6)
            },
            liability = new
            {
                hands,
                mean_peak_exposure = Math.Round(Mean(sumPeak, hands), 6),
                max_peak_exposure = maxPeak,
                p95_peak_exposure = Percentile(histogram, 0.95),
                p99_peak_exposure = Percentile(histogram, 0.99),
                pending_awards = pending,
                worst_machine_drawdown = worstDrawdown
            },
            probability = new
            {
                modeled_guesses = modeledGuesses,
                chosen_big = chosenBig,
                chosen_small = chosenSmall,
                modeled_win_cards = modeledWin,
                modeled_loss_cards = modeledLoss,
                modeled_tie_cards = modeledTie,
                modeled_remaining_cards = modeledRemaining,
                modeled_big_win_cards = modeledBig,
                modeled_small_win_cards = modeledSmall,
                modeled_win_probability_mean = modeledGuesses > 0 ? Math.Round(modeledProbabilitySum / modeledGuesses, 8) : 0d,
                modeled_win_rate = Math.Round(modeledWinRate, 8),
                modeled_tie_rate = Math.Round(modeledTieRate, 8),
                modeled_loss_rate = Math.Round(modeledLossRate, 8),
                observed_win_rate = Math.Round(observedWinRate, 8),
                observed_tie_rate = Math.Round(observedTieRate, 8),
                observed_loss_rate = Math.Round(observedLossRate, 8),
                exact_big_win_cards_per_guess = modeledGuesses > 0 ? Math.Round((double)modeledBig / modeledGuesses, 6) : 0d,
                exact_small_win_cards_per_guess = modeledGuesses > 0 ? Math.Round((double)modeledSmall / modeledGuesses, 6) : 0d,
                exact_tie_cards_per_guess = modeledGuesses > 0 ? Math.Round((double)modeledTie / modeledGuesses, 6) : 0d,
                exact_remaining_cards_per_guess = modeledGuesses > 0 ? Math.Round((double)modeledRemaining / modeledGuesses, 6) : 0d,
                modified_session_deck_guesses = modifiedDeckGuesses,
                modified_session_deck_share = modeledGuesses > 0 ? Math.Round((double)modifiedDeckGuesses / modeledGuesses, 8) : 0d,
                session_deck_modeled_win_rate = Math.Round(Ratio(sessionWin, sessionRemaining), 8),
                session_deck_modeled_tie_rate = Math.Round(Ratio(sessionTie, sessionRemaining), 8),
                session_deck_modeled_loss_rate = Math.Round(Ratio(sessionLoss, sessionRemaining), 8),
                session_deck_win_probability_mean = modeledGuesses > 0 ? Math.Round(sessionProbabilitySum / modeledGuesses, 8) : 0d,
                session_deck_avg_remaining_cards = modeledGuesses > 0 ? Math.Round((double)sessionRemaining / modeledGuesses, 6) : 0d,
                session_deck_avg_big_win_cards = modeledGuesses > 0 ? Math.Round((double)sessionBig / modeledGuesses, 6) : 0d,
                session_deck_avg_small_win_cards = modeledGuesses > 0 ? Math.Round((double)sessionSmall / modeledGuesses, 6) : 0d,
                session_deck_avg_tie_cards = modeledGuesses > 0 ? Math.Round((double)sessionTie / modeledGuesses, 6) : 0d
            },
            events = new
            {
                jackpot_hits = histories.Sum(row => row.Totals.JackpotHits),
                kent_hits = histories.Sum(row => row.Totals.KentHits),
                splits = histories.Sum(row => row.Totals.Splits),
                safe_fails = histories.Sum(row => row.Totals.SafeFails),
                board_closes = histories.Sum(row => row.Totals.BoardCloses),
                closes = histories.Sum(row => row.Totals.Closes),
                chosen_overrides = histories.Sum(row => row.Totals.ChosenOverrides)
            }
        };
    }

    internal static decimal Percentile(IReadOnlyDictionary<decimal, long> histogram, double percentile)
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

    private static double Mean(decimal sum, long count) => count > 0 ? (double)(sum / count) : 0d;
    private static double Mean(long sum, long count) => count > 0 ? (double)sum / count : 0d;
    private static double Ratio(long numerator, long denominator) => denominator > 0 ? (double)numerator / denominator : 0d;
}
