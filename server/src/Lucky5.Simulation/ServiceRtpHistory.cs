using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;

internal sealed record RtpHistoryRow(int Cabinet, decimal MinBet, decimal CloseThreshold, RtpStrategy Strategy,
    int History, ulong ServiceSeed, ulong PolicySeed, int Hands, RtpTotals Totals, decimal EndWallet,
    decimal EndMachine, decimal Pending, decimal[] OpeningPools, decimal[] ClosingPools)
{
    public decimal Debits => Totals.DealDebits + Totals.DrawDebits;
    public decimal Paid => Totals.SplitAwards + Totals.DirectAwards + Totals.DoubleUpAwards;
    public double Rtp => (double)(Paid / Debits);
}

internal sealed class RtpTotals
{
    public decimal DealDebits, DrawDebits, SplitAwards, DirectAwards, DoubleUpAwards, CashIn, CashOut;
    public decimal OriginalAwards, JackpotFaceAwards, PoolGrowth, PoolResets;
    public decimal SafeFailAwards, BoardCloseAwards;
    public int PartialDeals, PartialDraws, ZeroDraws, Visits, Closes, BoardCloses, JackpotHits, KentHits;
    public int BoardStarts, Guesses, Switches, LuckySwitches, SafeFails, Splits, LaterStepSplits, Losses, ChosenOverrides;
    public int[] SplitsByStep { get; } = new int[ServiceRtpPolicy.OpeningBoardGuesses];
}

internal static class ServiceRtpHistory
{
    public const decimal Funding = 200_000m;
    public const decimal OpeningWallet = 1_000_000_000m;
    private static readonly CancellationToken Ct = CancellationToken.None;

    public static async Task<RtpHistoryRow> RunAsync(int cabinet, RtpStrategy strategy, int history, int hands,
        ulong serviceSeed, ulong policySeed, Fixture? fixture = null, decimal? closeThresholdOverride = null)
    {
        var state = new InMemoryDataStore();
        var machine = state.Machines[cabinet];
        if ((fixture?.CloseThreshold ?? closeThresholdOverride) is decimal limit)
        {
            machine = new Machine
            {
                Id = machine.Id, GameId = machine.GameId, Name = machine.Name,
                MachineSerial = machine.MachineSerial, MachineSerie = machine.MachineSerie,
                VariantState = machine.VariantState, IsOpen = machine.IsOpen,
                MinBet = machine.MinBet, MaxBet = machine.MaxBet, BetIncrement = machine.BetIncrement,
                FirstRechargeCredit = machine.FirstRechargeCredit, SecondRechargeCredit = machine.SecondRechargeCredit,
                FirstRechargeBonus = machine.FirstRechargeBonus, SecondRechargeBonus = machine.SecondRechargeBonus,
                CloseThresholdOverride = limit
            };
            state.Machines[cabinet] = machine;
        }
        var user = new User { Username = "rtp-fixture", IsOtpVerified = true };
        var storage = new InMemoryDataStoreAdapter(state);
        await storage.CreateUserAsync(user);
        await storage.CreateProfileAsync(new MemberProfile { UserId = user.Id, Username = user.Username, WalletBalance = OpeningWallet });
        var game = new GameService(storage, new HistoryEntropy(serviceSeed, fixture?.RoundSeeds));
        var policy = new ServiceRtpPolicy(strategy, policySeed);
        var audit = new PostingAudit(state, user.Id, cabinet);
        var totals = audit.Totals;
        var pools = state.MachineLedgers[cabinet];
        var openingPools = PoolValues(pools);
        var funding = fixture?.Funding ?? Funding;

        for (var index = 0; index < hands; index++)
        {
            if (audit.Machine == 0)
            {
                if (index > 0) await game.ResetMachineAsync(user.Id, cabinet, Ct);
                var funded = await game.CashInAsync(user.Id, cabinet, funding, Ct);
                audit.Transfer("MachineCashIn", funding);
                audit.CheckSession(funded);
                totals.Visits++;
            }

            var stake = Math.Min(machine.MinBet, audit.Machine);
            var before = PoolValues(pools);
            var deal = await game.DealAsync(user.Id, new DealRequest(cabinet, stake), Ct);
            audit.Post("Bet", -stake, deal.RoundId, deal.MachineCreditsAfterBet);
            Require(deal.BetAmount == stake, "DEAL receipt stake differs from the charged stake");
            if (stake < machine.MinBet) totals.PartialDeals++;
            var afterDeal = PoolValues(pools);
            var advertised = deal.Jackpots ?? throw new InvalidOperationException("Missing DEAL pools");
            var accruedDeal = Contribute(before, advertised.FullHouseRank, advertised.ActiveFourOfAKindSlot);
            Require(accruedDeal.SequenceEqual(afterDeal), "DEAL pool contributions differ from the production rule");

            var advice = deal.AdvisedHolds ?? throw new InvalidOperationException("Missing visible DEAL advice");
            var holds = policy.ChooseHolds(deal.Cards.Select(Card).ToArray(), advice, (int)stake, index);
            if (!holds.Order().SequenceEqual(advice.Order())) totals.ChosenOverrides++;
            var expectedAnte = MachineWagerRules.DrawAnte(stake, audit.Machine);
            var draw = await game.DrawAsync(user.Id, new DrawRequest(deal.RoundId, holds), Ct);
            Require(draw.ChargedDrawAnte == expectedAnte, "DRAW receipt ante differs from the affordable ante");
            audit.Post("DrawBet", -expectedAnte, deal.RoundId, draw.MachineCreditsAfterRound);
            if (expectedAnte == 0) totals.ZeroDraws++;
            else if (expectedAnte < stake) totals.PartialDraws++;
            var round = state.ActiveRounds[deal.RoundId];
            var afterDraw = PoolValues(pools);
            var accruedDraw = Contribute(afterDeal, advertised.FullHouseRank, advertised.ActiveFourOfAKindSlot);
            var reset = accruedDraw.Zip(afterDraw, (expected, actual) => expected - actual).ToArray();
            Require(reset.All(amount => amount >= 0) && reset.Count(amount => amount > 0) == (draw.JackpotWon > 0 ? 1 : 0),
                "DRAW pool changes do not match a single reported jackpot reset");
            if (draw.JackpotWon > 0)
            {
                var winningPool = Array.FindIndex(reset, amount => amount > 0);
                Require(accruedDraw[winningPool] == draw.JackpotWon, "Jackpot face amount differs from the reset pool");
                totals.JackpotHits++;
                if (winningPool == 4) totals.KentHits++;
            }
            totals.PoolGrowth += accruedDeal.Sum() - before.Sum() + accruedDraw.Sum() - afterDeal.Sum();
            totals.PoolResets += reset.Sum();
            totals.JackpotFaceAwards += draw.JackpotWon;
            totals.OriginalAwards += draw.WinAmount;

            if (draw.WinAmount > 0)
                await SettleAsync(game, user.Id, cabinet, audit, policy, draw, index, (int)stake);
            audit.EndHand(round);

            var session = await game.GetMachineSessionAsync(user.Id, cabinet, Ct);
            audit.CheckSession(session);
            if (session.IsMachineClosed)
            {
                totals.Closes++;
                var amount = audit.Machine;
                var emptied = await game.CashOutAsync(user.Id, cabinet, Ct);
                audit.Transfer("MachineCashOut", amount);
                audit.CheckSession(emptied);
            }
        }

        var pending = state.ActiveRounds.Values.Sum(round => round.OutstandingAward);
        var closingPools = PoolValues(pools);
        var result = new RtpHistoryRow(cabinet, machine.MinBet, machine.CloseThreshold, strategy, history,
            serviceSeed, policySeed, hands, totals, audit.Wallet, audit.Machine, pending, openingPools, closingPools);
        Require(result.Debits > 0 && pending == 0 && pools.RoundCount == hands, "History ended with unsettled or missing hands");
        Require(pools.CapitalIn == result.Debits && pools.CapitalOut == result.Paid, "Cabinet capital differs from reconciled postings");
        Require(openingPools.Sum() + totals.PoolGrowth - totals.PoolResets == closingPools.Sum(), "History pool accounting differs");
        Require(audit.Wallet + audit.Machine == OpeningWallet - result.Debits + result.Paid, "History cash accounting differs");
        return result;
    }

    private static async Task SettleAsync(GameService game, Guid user, int cabinet, PostingAudit audit,
        ServiceRtpPolicy policy, DrawResultDto draw, int hand, int stake)
    {
        var round = draw.RoundId;
        if (draw.DoubleUpAvailable && policy.OpensBoard(hand) && !(await game.GetMachineSessionAsync(user, cabinet, Ct)).IsMachineClosed)
        {
            var board = await game.StartDoubleUpAsync(user, round, Ct);
            audit.NoPostings();
            Require(board.Status == "Started" && board.CurrentRoundIndex == 0 && board.CurrentAmount == draw.WinAmount,
                "Double-up started at the wrong step or amount");
            audit.Totals.BoardStarts++;
            var seen = new HashSet<CleanRoomCard>();
            var spentStep = -1;
            var switchedAtStep = false;
            while (true)
            {
                var dealer = Card(board.DealerCard!);
                seen.Add(dealer);
                var step = board.CurrentRoundIndex;
                var move = policy.ChooseMove(new VisibleBoard(dealer, seen, step, (int)board.CurrentAmount,
                    board.SwitchesRemaining, board.IsNoLoseActive, board.CurrentAmount > 1m && spentStep != step, stake), switchedAtStep);
                if (move.Switch)
                {
                    board = await game.SwitchDealerAsync(user, round, Ct);
                    audit.Totals.Switches++;
                    if (board.Status == "MachineClosed") { audit.Terminal(round, board); return; }
                    audit.NoPostings();
                    Require(board.Status is "Lucky5" or "Switched" && board.CurrentRoundIndex == step, "SWITCH changed or ended the step");
                    if (board.Status == "Lucky5") audit.Totals.LuckySwitches++;
                    switchedAtStep = true;
                    continue;
                }
                if (move.Guess is null) break;
                if (move.Split)
                {
                    var credited = decimal.Floor(board.CurrentAmount / 2);
                    var split = await game.TakeHalfAsync(user, round, Ct, step);
                    Require(split.Status == "TookHalf" && split.CurrentRoundIndex == step
                        && split.CurrentAmount == board.CurrentAmount - credited, "TAKE HALF did not retain the odd remainder");
                    audit.Post("TakeHalf", credited, round, split.WalletBalance);
                    audit.Totals.Splits++;
                    audit.Totals.SplitsByStep[step]++;
                    if (step > 0) audit.Totals.LaterStepSplits++;
                    spentStep = step;
                }
                board = await game.GuessDoubleUpAsync(user, round, move.Guess, Ct);
                audit.Totals.Guesses++;
                if (board.Status != "Win") { audit.Terminal(round, board); return; }
                audit.NoPostings();
                Require(board.CurrentRoundIndex == step + 1 && board.WalletBalance == audit.Machine,
                    "Nonterminal guess posted credits or failed to advance exactly one step");
                if (board.ChallengerCard is not null) seen.Add(Card(board.ChallengerCard));
                switchedAtStep = false;
            }
            var terminal = await game.CashoutDoubleUpAsync(user, round, Ct);
            Require(terminal.CurrentAmount == board.CurrentAmount, "Collection receipt differs from the outstanding board");
            audit.Post("DoubleUpCashout", board.CurrentAmount, round, terminal.WalletBalance);
        }
        else
        {
            var terminal = await game.CashoutDoubleUpAsync(user, round, Ct);
            Require(terminal.CurrentAmount == draw.WinAmount, "Collection receipt differs from the outstanding draw award");
            audit.Post("Cashout", draw.WinAmount, round, terminal.WalletBalance);
        }
    }

    private static CleanRoomCard Card(PokerCardDto card) => CleanRoomCard.FromCode(card.Code!);
    private static decimal[] PoolValues(MachineLedgerState ledger) =>
        [ledger.JackpotFullHouse, ledger.JackpotFourOfAKindA, ledger.JackpotFourOfAKindB, ledger.JackpotStraightFlush, ledger.JackpotKent];

    private static decimal[] Contribute(decimal[] values, int rank, int slot)
    {
        var copy = new MachineLedgerState { JackpotFullHouse = values[0], JackpotFullHouseRank = rank,
            JackpotFourOfAKindA = values[1], JackpotFourOfAKindB = values[2], JackpotStraightFlush = values[3], JackpotKent = values[4] };
        ProgressivePools.Contribute(copy, EngineConfig.Default, slot);
        return PoolValues(copy);
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal sealed record Fixture(decimal Funding, ulong[] RoundSeeds, decimal? CloseThreshold = null);

    private sealed class HistoryEntropy(ulong seed, ulong[]? fixture) : IEntropyGenerator
    {
        private readonly SplitMix64Rng random = new(seed);
        private int offset;
        public ulong CreateSeed(Guid userId, int machineId, decimal betAmount, MachineLedgerState ledger)
            => fixture is null ? random.NextUInt64() : fixture[offset++];
    }

    private sealed class PostingAudit(InMemoryDataStore store, Guid user, int cabinet)
    {
        private int offset;
        private decimal handAwards;
        public RtpTotals Totals { get; } = new();
        public decimal Machine { get; private set; }
        public decimal Wallet { get; private set; } = OpeningWallet;

        public void Post(string type, decimal amount, Guid round, decimal observedCredits)
        {
            Machine += amount;
            var expectedBalance = type == "Bet" ? Wallet : Machine;
            Check(type, amount, round.ToString("N"), expectedBalance);
            Require(Machine == observedCredits && Machine >= 0, $"{type} credit meter does not reconcile");
            switch (type)
            {
                case "Bet": Totals.DealDebits -= amount; break;
                case "DrawBet": Totals.DrawDebits -= amount; break;
                case "TakeHalf": Totals.SplitAwards += amount; handAwards += amount; break;
                case "Cashout": Totals.DirectAwards += amount; handAwards += amount; break;
                case "DoubleUpCashout": Totals.DoubleUpAwards += amount; handAwards += amount; break;
                case "DoubleUpLoss" when amount == 0: break;
                default: throw new InvalidOperationException($"Unexpected posting {type}");
            }
        }

        public void Transfer(string type, decimal amount)
        {
            var cashIn = type == "MachineCashIn";
            var signed = cashIn ? -amount : amount;
            Machine -= signed;
            Wallet += signed;
            Check(type, signed, $"machine:{cabinet}:{(cashIn ? "cashin" : "cashout")}", Wallet);
            if (cashIn) Totals.CashIn += amount;
            else Totals.CashOut += amount;
        }

        public void Terminal(Guid round, DoubleUpResultDto result)
        {
            switch (result.Status)
            {
                case "MachineClosed": Totals.BoardCloses++; Totals.BoardCloseAwards += result.CurrentAmount; break;
                case "SafeFail": Totals.SafeFails++; Totals.SafeFailAwards += result.CurrentAmount; break;
                case "Lose": Totals.Losses++; break;
                default: throw new InvalidOperationException($"Unexpected double-up outcome {result.Status}");
            }
            Post(result.CurrentAmount > 0 ? "DoubleUpCashout" : "DoubleUpLoss", result.CurrentAmount, round, result.WalletBalance);
        }

        public void CheckSession(MachineSessionDto session)
        {
            NoPostings();
            Require(session.WalletBalance == Wallet && session.MachineCredits == Machine && session.ReservedStake == 0,
                "Service session meter or wallet differs from reconciled postings");
        }

        public void EndHand(GameRound round)
        {
            NoPostings();
            Require(round.IsCompleted && round.OutstandingAward == 0m && round.SettledAmount == handAwards,
                "Final round liability or settlement differs from reconciled postings");
            handAwards = 0;
        }

        public void NoPostings() => Require(offset == store.WalletLedger.Count, "Unexpected additional ledger posting");

        private void Check(string type, decimal amount, string reference, decimal balance)
        {
            Require(store.WalletLedger.Count == offset + 1, $"Expected one {type} ledger posting");
            var entry = store.WalletLedger[offset++];
            Require(entry.UserId == user && entry.Type == type && entry.Amount == amount
                && entry.Reference == reference && entry.BalanceAfter == balance,
                $"{type} posting differs from its service movement");
        }
    }
}
