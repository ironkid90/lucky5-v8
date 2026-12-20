internal static class ServiceRtpFixtures
{
    internal static async Task RunAsync()
    {
        var partial = await ServiceRtpHistory.RunAsync(1, RtpStrategy.Collect, 1, 1, 0, 0,
            new(Funding: 2_650, RoundSeeds: [2]));
        ServiceRtpHistory.Require(partial.Totals.DealDebits == 2_500 && partial.Totals.DrawDebits == 150
            && partial.Totals.PartialDraws == 1, "Expected a real 2,500 DEAL and a partial 150 DRAW posting");
        Console.WriteLine("partial-draw: 2,500 DEAL, 150 DRAW");

        var lastHand = await ServiceRtpHistory.RunAsync(2, RtpStrategy.Collect, 1, 1, 0, 0,
            new(Funding: 650, RoundSeeds: [2]));
        ServiceRtpHistory.Require(lastHand.Totals.DealDebits == 650 && lastHand.Totals.DrawDebits == 0
            && lastHand.Totals.PartialDeals == 1 && lastHand.Totals.ZeroDraws == 1,
            "Expected a below-minimum 650 DEAL with an acknowledged zero DRAW posting");
        Console.WriteLine("zero-draw: 650 DEAL, 0 DRAW");

        var visits = await ServiceRtpHistory.RunAsync(2, RtpStrategy.Collect, 1, 6, 0, 0,
            new(Funding: 5_000, RoundSeeds: [2, 2, 2, 2, 2, 2]));
        ServiceRtpHistory.Require(visits.Totals.Visits > 1 && visits.Totals.CashIn == 5_000m * visits.Totals.Visits,
            "Expected a new visit after credit exhaustion with a real refill");
        Console.WriteLine($"exhaustion: {visits.Totals.Visits} visits, {visits.Totals.CashIn} transferred in");

        var jackpot = await ServiceRtpHistory.RunAsync(1, RtpStrategy.Collect, 1, 1, 0, 0,
            new(Funding: 650, RoundSeeds: [13_715]));
        ServiceRtpHistory.Require(jackpot.Totals.JackpotHits == 1 && jackpot.Totals.JackpotFaceAwards == 201_000
            && jackpot.Totals.PoolResets == 1_000 && jackpot.Paid == 201_000,
            "Expected one progressive award and its matching pool reset without duplicate credit");
        Console.WriteLine("jackpot: 201,000 awarded once, 1,000 removed from the pool above its reset floor");

        var split = await ServiceRtpHistory.RunAsync(3, RtpStrategy.AggressiveSplit, 1, 1, 0, 0,
            new(Funding: 101, RoundSeeds: [1]));
        ServiceRtpHistory.Require(split.Totals.OriginalAwards == 505 && split.Totals.Splits == 3
            && split.Totals.LaterStepSplits == 2 && split.Totals.SplitAwards == 758 && split.Totals.Losses == 1
            && split.Totals.DoubleUpAwards == 0, "Expected an odd award, two renewed allowances and a terminal loss without a second collection");
        Console.WriteLine("odd-split: 505 opening award, splits of 252, 253 and 253, terminal loss, 758 realized");

        var close = await ServiceRtpHistory.RunAsync(3, RtpStrategy.Collect, 1, 1, 0, 0,
            new(Funding: 10_100, RoundSeeds: [1], CloseThreshold: 20_000));
        ServiceRtpHistory.Require(close.Totals.Closes == 1 && close.Paid > 0 && close.Totals.CashOut == close.Paid
            && close.EndMachine == 0, "Expected one controlled close with collection and a separate wallet transfer");
        Console.WriteLine($"forced-close fixture: {close.Paid} awarded, {close.Totals.CashOut} transferred, {close.Pending} pending");

        var boardClose = await ServiceRtpHistory.RunAsync(3, RtpStrategy.AggressiveSplit, 1, 1, 0, 0,
            new(Funding: 10_100, RoundSeeds: [1], CloseThreshold: 20_000));
        ServiceRtpHistory.Require(boardClose.Totals.BoardCloses == 1 && boardClose.Totals.Closes == 1
            && boardClose.Totals.SplitAwards == 25_000 && boardClose.Totals.DoubleUpAwards == 50_000
            && boardClose.Totals.CashOut == 75_000 && boardClose.Pending == 0,
            "Expected one true double-up close with 25,000 split, 50,000 terminal award and a separate 75,000 transfer");
        Console.WriteLine("forced board close: 25,000 split, 50,000 terminal award, 75,000 transferred, 0 pending");

        var historical = await ServiceRtpHistory.RunAsync(3, RtpStrategy.AggressiveSplit, 1, 1, 0, 0,
            new(Funding: 10_100, RoundSeeds: [1]), closeThresholdOverride: 40_000_000m);
        ServiceRtpHistory.Require(historical.CloseThreshold == 40_000_000m && historical.MinBet == boardClose.MinBet
            && historical.Debits == boardClose.Debits && historical.Totals.Closes == 0 && historical.Totals.CashOut == 0,
            "Historical threshold must preserve wagering and avoid the same fixture's low-threshold close");
        Console.WriteLine("historical threshold: same wager and seed, 40M close limit, no close or cash-out transfer");
    }
}
