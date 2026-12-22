namespace Lucky5.Tests;

using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;

public static class CabinetCommandIntegrityTests
{
    public static async Task RunAsync(List<string> failures)
    {
        await StakeReservationLifecycleAsync(failures);
        await CashInCommandUsesAuthoritativeDualWalletAndIsIdempotentAsync(failures);
        await DuplicateCommandWithDifferentContentIsRejectedAsync(failures);
        await StaleExpectedStateVersionRejectsBeforeMutationAsync(failures);
        await DoubleUpSwitchCommandsConsumeNextDealerAsync(failures);
        await JackpotRankChangeCommandUpdatesIdleFundedSessionAsync(failures);
        await StaleBetDealHoldDrawReturnStructuredConflictWithAuthoritativeSnapshotAsync(failures);
        await EnvelopeCabinetIdAndRoundIdAreValidatedAndHashedAsync(failures);
        await TransientDatabaseConcurrencyRetryConvergesWithoutDuplicateDebitAsync(failures);
        await ExhaustedConcurrencyRetryAndExpiredReservationReturnStructured409ConflictAsync(failures);
    }

    private static async Task CashInCommandUsesAuthoritativeDualWalletAndIsIdempotentAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000001");
        SeedPlayer(store, userId, "cabinet-cashin", walletBalance: 100_000m, credit: 150_000m);
        var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
        var session = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machineId, CancellationToken.None);

        var command = BuildCommand(
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000001"),
            type: "cash_in",
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey: "cashin-command-0001",
            payload: new Dictionary<string, object?> { ["amount"] = "200000" });

        var accepted = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        var profileAfterFirst = store.MemberProfiles[userId];
        var sessionAfterFirst = GetSession(store, userId, machineId);
        var ledgerAfterFirst = store.Ledger.Where(row => row.UserId == userId).ToArray();

        Assert(
            failures,
            "Cabinet cash-in should be accepted and advance backend-owned state/sequence versions.",
            accepted.Accepted && accepted.Status == "accepted" && accepted.StateVersion == snapshot.StateVersion + 1 && accepted.SequenceNumber == snapshot.SequenceNumber + 1);
        Assert(
            failures,
            "Cabinet cash-in should consume Credit before WalletBalance under backend authority.",
            profileAfterFirst.Credit == 0m && profileAfterFirst.WalletBalance == 50_000m);
        Assert(
            failures,
            "Cabinet cash-in should credit the authoritative machine session exactly once.",
            sessionAfterFirst.MachineCredits == 200_000m && sessionAfterFirst.TotalCashIn == 200_000m);
        Assert(
            failures,
            "Cabinet cash-in should append one wallet ledger row with the wallet balance after debit.",
            ledgerAfterFirst.Length == 1
            && ledgerAfterFirst[0].Amount == -200_000m
            && ledgerAfterFirst[0].BalanceAfter == 50_000m
            && ledgerAfterFirst[0].Type == "MachineCashIn");

        var duplicate = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        var profileAfterDuplicate = store.MemberProfiles[userId];
        var sessionAfterDuplicate = GetSession(store, userId, machineId);
        var ledgerAfterDuplicate = store.Ledger.Where(row => row.UserId == userId).ToArray();

        Assert(
            failures,
            "Replaying the identical cabinet command should return an idempotent duplicate result, not execute the debit again.",
            duplicate.Accepted
            && duplicate.Status == "duplicate"
            && duplicate.StateVersion == accepted.StateVersion
            && duplicate.SequenceNumber == accepted.SequenceNumber);
        Assert(
            failures,
            "Duplicate cabinet cash-in should not debit wallet/credit a second time.",
            profileAfterDuplicate.Credit == 0m && profileAfterDuplicate.WalletBalance == 50_000m);
        Assert(
            failures,
            "Duplicate cabinet cash-in should not add machine credits or ledger entries a second time.",
            sessionAfterDuplicate.MachineCredits == 200_000m
            && sessionAfterDuplicate.TotalCashIn == 200_000m
            && ledgerAfterDuplicate.Length == 1);
    }

    private static async Task DuplicateCommandWithDifferentContentIsRejectedAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000002");
        SeedPlayer(store, userId, "cabinet-conflict", walletBalance: 1_000_000m, credit: 0m);
        var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
        var session = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machineId, CancellationToken.None);

        var first = BuildCommand(
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000002"),
            type: "cash_in",
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey: "cashin-command-0002",
            payload: new Dictionary<string, object?> { ["amount"] = "200000" });

        var accepted = await service.SubmitCabinetCommandAsync(userId, first, CancellationToken.None);
        var walletAfterFirst = store.MemberProfiles[userId].WalletBalance;
        var ledgerCountAfterFirst = store.Ledger.Count(row => row.UserId == userId);

        var conflicting = first with
        {
            CommandId = Guid.Parse("22000000-1000-0000-0000-000000000003"),
            ExpectedStateVersion = accepted.StateVersion,
            Payload = new Dictionary<string, object?> { ["amount"] = "400000" }
        };

        var rejected = await service.SubmitCabinetCommandAsync(userId, conflicting, CancellationToken.None);

        Assert(
            failures,
            "Reusing a cabinet idempotency key with different command content should be rejected as a conflict.",
            !rejected.Accepted
            && rejected.Status == "rejected"
            && rejected.Error?.Code == "IDEMPOTENCY_CONFLICT"
            && rejected.Snapshot is not null);
        Assert(
            failures,
            "Conflicting duplicate cabinet command should not mutate wallet, machine credits, or ledger rows.",
            store.MemberProfiles[userId].WalletBalance == walletAfterFirst
            && GetSession(store, userId, machineId).MachineCredits == 200_000m
            && store.Ledger.Count(row => row.UserId == userId) == ledgerCountAfterFirst);
    }

    private static async Task StaleExpectedStateVersionRejectsBeforeMutationAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000003");
        SeedPlayer(store, userId, "cabinet-stale", walletBalance: 1_000_000m, credit: 0m);
        var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
        var session = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machineId, CancellationToken.None);

        var first = BuildCommand(
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000004"),
            type: "cash_in",
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey: "cashin-command-0003",
            payload: new Dictionary<string, object?> { ["amount"] = "200000" });

        var accepted = await service.SubmitCabinetCommandAsync(userId, first, CancellationToken.None);
        var walletAfterFirst = store.MemberProfiles[userId].WalletBalance;
        var ledgerCountAfterFirst = store.Ledger.Count(row => row.UserId == userId);

        var stale = BuildCommand(
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000005"),
            type: "cash_in",
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey: "cashin-command-0004",
            payload: new Dictionary<string, object?> { ["amount"] = "200000" });

        var rejected = await service.SubmitCabinetCommandAsync(userId, stale, CancellationToken.None);

        Assert(
            failures,
            "Cabinet command with stale expected_state_version should be rejected with a recovery snapshot.",
            !rejected.Accepted
            && rejected.Status == "stale_state"
            && rejected.Error?.Code == "STALE_STATE"
            && rejected.Error?.Message != "OK"
            && !string.IsNullOrWhiteSpace(rejected.Error?.Message)
            && rejected.Snapshot is not null
            && rejected.StateVersion == accepted.StateVersion);
        Assert(
            failures,
            "Stale cabinet command should not mutate wallet, session credits, or ledger rows before reconciliation.",
            store.MemberProfiles[userId].WalletBalance == walletAfterFirst
            && GetSession(store, userId, machineId).MachineCredits == 200_000m
            && store.Ledger.Count(row => row.UserId == userId) == ledgerCountAfterFirst);

        var duplicateStale = await service.SubmitCabinetCommandAsync(userId, stale, CancellationToken.None);
        Assert(
            failures,
            "Replaying the same stale command should return the cached duplicate rejection without mutation.",
            !duplicateStale.Accepted
            && duplicateStale.Status == "duplicate"
            && store.MemberProfiles[userId].WalletBalance == walletAfterFirst
            && store.Ledger.Count(row => row.UserId == userId) == ledgerCountAfterFirst);
    }

    private static async Task DoubleUpSwitchCommandsConsumeNextDealerAsync(List<string> failures)
    {
        await AssertDoubleUpDealerSwitchCommandAsync(
            failures,
            commandType: "double_up_switch",
            userId: Guid.Parse("22000000-0000-0000-0000-000000000004"),
            roundId: Guid.Parse("33000000-0000-0000-0000-000000000001"),
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000006"),
            secondCommandId: Guid.Parse("22000000-1000-0000-0000-000000000009"),
            username: "cabinet-du-switch",
            idempotencyKey: "du-switch-command-0001",
            secondIdempotencyKey: "du-switch-command-0002",
            acceptedMessage: "double_up_switch cabinet command should be accepted as the BET dealer-switch action.",
            mutationMessage: "double_up_switch cabinet command should consume the next deterministic double-up dealer card.");

        await AssertDoubleUpDealerSwitchCommandAsync(
            failures,
            commandType: "swap_double_up_card",
            userId: Guid.Parse("22000000-0000-0000-0000-000000000006"),
            roundId: Guid.Parse("33000000-0000-0000-0000-000000000002"),
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000008"),
            secondCommandId: Guid.Parse("22000000-1000-0000-0000-000000000010"),
            username: "cabinet-du-switch-legacy",
            idempotencyKey: "du-switch-legacy-command-0001",
            secondIdempotencyKey: "du-switch-legacy-command-0002",
            acceptedMessage: "Legacy swap_double_up_card cabinet command should be accepted as the dealer-switch action used by older clients.",
            mutationMessage: "Legacy swap_double_up_card command should consume the next deterministic double-up dealer card.");
    }

    private static async Task AssertDoubleUpDealerSwitchCommandAsync(
        List<string> failures,
        string commandType,
        Guid userId,
        Guid roundId,
        Guid commandId,
        Guid secondCommandId,
        string username,
        string idempotencyKey,
        string secondIdempotencyKey,
        string acceptedMessage,
        string mutationMessage)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        SeedPlayer(store, userId, username, walletBalance: 1_000_000m, credit: 0m);
        var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
        var session = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);

        var hand = FiveCardDrawEngine.ParseCards(["AH", "AD", "8C", "8H", "2S"]).ToArray();
        var drawn = new FiveCardDrawState(
            SeedToken: 0xD055UL,
            Deck: hand,
            Hand: hand,
            DrawIndex: 5,
            Held: [false, false, false, false, false],
            Phase: RoundPhase.Drawn,
            State: RoundState.Evaluate);
        var duSession = Lucky5DoubleUpEngine.CreateSessionFromDeck(
            seedRoot: 0xD0B1EUL,
            deck: FiveCardDrawEngine.ParseCards(["9H", "AS", "4C", "2D"]),
            openingAmount: 10_000,
            machineCreditBaseline: 500_000);
        var round = new GameRound
        {
            RoundId = roundId,
            UserId = userId,
            MachineId = machineId,
            BetAmount = 5_000m,
            InitialCards = hand.Select(card => card.ToLegacyPokerCard()).ToList(),
            FinalCards = hand.Select(card => card.ToLegacyPokerCard()).ToList(),
            HandRank = "TwoPair",
            WinAmount = 10_000m,
            OriginalWinAmount = 10_000m,
            IsCompleted = true,
            IsPayoutSettled = false,
            DoubleUpOffered = true,
            DoubleUpSession = duSession,
            CleanRoomState = drawn
        };

        store.ActiveRounds[round.RoundId] = round;
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machineId, CancellationToken.None);
        var payload = new Dictionary<string, object?> { ["round_id"] = round.RoundId };
        if (commandType == "swap_double_up_card")
        {
            payload["swap_position"] = 0;
        }

        var command = BuildCommand(
            commandId,
            type: commandType,
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey,
            payload);

        var accepted = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        var saved = store.ActiveRounds[round.RoundId];

        Assert(
            failures,
            acceptedMessage,
            accepted.Accepted
            && accepted.Status == "accepted"
            && accepted.Error is null
            && accepted.StateVersion == snapshot.StateVersion + 1);
        Assert(
            failures,
            mutationMessage,
            saved.DoubleUpSession is not null
            && saved.DoubleUpSession.DealerIndex == 1
            && saved.DoubleUpSession.SwitchCountInRound == 1
            && saved.DoubleUpSession.DealerCard.Code == "AS");
        Assert(
            failures,
            "Cabinet snapshot should keep BET/dealer-switch enabled while switches remain.",
            accepted.Snapshot?.DoubleUp.SwitchesRemaining == 1
            && accepted.Snapshot.Buttons.Any(button => button.Id == "double_up_switch" && button.Enabled && button.Visible));

        var secondPayload = new Dictionary<string, object?> { ["round_id"] = round.RoundId };
        if (commandType == "swap_double_up_card")
        {
            secondPayload["swap_position"] = 0;
        }

        var secondCommand = BuildCommand(
            secondCommandId,
            type: commandType,
            machineId,
            session.SessionId,
            expectedStateVersion: accepted.StateVersion,
            secondIdempotencyKey,
            secondPayload);

        var secondAccepted = await service.SubmitCabinetCommandAsync(userId, secondCommand, CancellationToken.None);
        var secondSaved = store.ActiveRounds[round.RoundId];

        Assert(
            failures,
            "Cabinet dealer switch should accept the final remaining switch in the current double-up round.",
            secondAccepted.Accepted
            && secondAccepted.Status == "accepted"
            && secondAccepted.Error is null
            && secondSaved.DoubleUpSession is not null
            && secondSaved.DoubleUpSession.DealerIndex == 2
            && secondSaved.DoubleUpSession.SwitchCountInRound == 2
            && secondSaved.DoubleUpSession.DealerCard.Code == "4C");
        Assert(
            failures,
            "Cabinet snapshot should disable BET/dealer-switch after switches_remaining reaches zero.",
            secondAccepted.Snapshot?.DoubleUp.SwitchesRemaining == 0
            && secondAccepted.Snapshot.Buttons.Any(button => button.Id == "double_up_switch" && !button.Enabled && button.Visible));
    }

    private static async Task JackpotRankChangeCommandUpdatesIdleFundedSessionAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000005");
        SeedPlayer(store, userId, "cabinet-fh-switch", walletBalance: 1_000_000m, credit: 0m);
        var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;

        await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);
        var session = GetSession(store, userId, machineId);
        
        // Take a bet to 'arm' the machine for FH rank adjustment
        await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "reserve_stake", machineId, session.SessionId, 0, "arm-bet-fh",
            new Dictionary<string, object?> { ["bet_amount"] = store.Machines[machineId].MinBet }), CancellationToken.None);

        var snapshot = await service.GetCabinetSnapshotAsync(userId, machineId, CancellationToken.None);
        var command = BuildCommand(
            commandId: Guid.Parse("22000000-1000-0000-0000-000000000007"),
            type: "jackpot_rank_change",
            machineId,
            session.SessionId,
            expectedStateVersion: snapshot.StateVersion,
            idempotencyKey: "fh-rank-command-0001",
            payload: new Dictionary<string, object?> { ["rank"] = 13 });

        var accepted = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        var ledger = store.MachineLedgers[machineId];

        Assert(
            failures,
            "Idle armed cabinet snapshots should enable HOLD[0] as the player-facing Full House rank switch.",
            snapshot.GameState == "idle"
            && snapshot.Buttons.Any(button => button.Id == "hold_0" && button.Enabled && button.Visible));
        Assert(
            failures,
            "Cabinet jackpot_rank_change should update the authoritative Full House rank through the command envelope.",
            accepted.Accepted
            && accepted.Status == "accepted"
            && accepted.Event?.EventType == "jackpot_updated"
            && ledger.JackpotFullHouseRank == 13
            && accepted.Snapshot?.Jackpot.FullHouseRank == 13);
    }

    private static async Task StakeReservationLifecycleAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var user = Guid.NewGuid();
        SeedPlayer(store, user, "reservation", 200_000m, 0m);
        var machine = store.Machines.Values.First(m => m.IsOpen);
        await service.CashInAsync(user, machine.Id, machine.MinBet, CancellationToken.None);
        var session = GetSession(store, user, machine.Id);
        var idleSnapshot = await service.GetCabinetSnapshotAsync(user, machine.Id, CancellationToken.None);
        Assert(failures, "Idle funded cabinet prompts PLACE YOUR BET until stake is reserved",
            idleSnapshot.Evaluation.Message == "PLACE YOUR BET"
            && idleSnapshot.Session.IsArmed == false
            && idleSnapshot.Credits.Stake == "0");
        var cursor = await service.GetCabinetStateCursorAsync(user, machine.Id, CancellationToken.None);
        var command = BuildCommand(Guid.NewGuid(), "reserve_stake", machine.Id, session.SessionId,
            cursor.StateVersion, Guid.NewGuid().ToString(), new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet });
        var reserved = await service.SubmitCabinetCommandAsync(user, command, CancellationToken.None);
        Assert(failures, "BET must reserve and debit before DEAL", reserved.Accepted && session.MachineCredits == 0m && session.ReservedStake == machine.MinBet);
        Assert(failures, "Reserved idle cabinet arms DEAL and stops showing OK/PRESS DEAL without a hold",
            reserved.Snapshot is not null
            && reserved.Snapshot.Session.IsArmed
            && reserved.Snapshot.Evaluation.Message == "PRESS DEAL"
            && decimal.Parse(reserved.Snapshot.Credits.Stake, System.Globalization.CultureInfo.InvariantCulture) == machine.MinBet);
        if (!reserved.Accepted) return;
        var duplicate = await service.SubmitCabinetCommandAsync(user, command, CancellationToken.None);
        Assert(failures, "reserve retry must not double debit", duplicate.Status == "duplicate" && session.ReservedStake == machine.MinBet);
        var recovered = await service.GetMachineSessionAsync(user, machine.Id, CancellationToken.None);
        Assert(failures, "reserved-zero-credit session retains cash-in", recovered.TotalCashIn == machine.MinBet);
        var id = session.ReservationId;
        var dealt = await service.DealAsync(user, new Lucky5.Application.Requests.DealRequest(machine.Id, machine.MinBet, id), CancellationToken.None);
        Assert(failures, "DEAL consumes reservation without double charge", session.MachineCredits == 0m && session.ReservedStake == 0m && dealt.BetAmount == machine.MinBet);
        var retry = await service.DealAsync(user, new Lucky5.Application.Requests.DealRequest(machine.Id, machine.MinBet, id), CancellationToken.None);
        Assert(failures, "reservation DEAL retry returns identical round", retry.RoundId == dealt.RoundId && store.ActiveRounds.Count == 1);
    }

    private static async Task StaleBetDealHoldDrawReturnStructuredConflictWithAuthoritativeSnapshotAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000021");
        SeedPlayer(store, userId, "cabinet-stale-matrix", walletBalance: 500_000m, credit: 0m);
        var machine = store.Machines.Values.First(m => m.IsOpen);
        await service.CashInAsync(userId, machine.Id, 100_000m, CancellationToken.None);
        var session = GetSession(store, userId, machine.Id);
        var initial = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);

        // Tab A reserves stake -> version advances.
        var tabAReserve = BuildCommand(Guid.NewGuid(), "reserve_stake", machine.Id, session.SessionId,
            initial.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet },
            cabinetId: machine.Id);
        var reserved = await service.SubmitCabinetCommandAsync(userId, tabAReserve, CancellationToken.None);
        Assert(failures, "Tab A reserve_stake succeeds", reserved.Accepted && reserved.Snapshot is not null);

        // Tab B sends stale BET with old expected state version -> structured stale_state + snapshot.
        var tabBStaleBet = BuildCommand(Guid.NewGuid(), "reserve_stake", machine.Id, session.SessionId,
            initial.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet },
            cabinetId: machine.Id);
        var staleBet = await service.SubmitCabinetCommandAsync(userId, tabBStaleBet, CancellationToken.None);
        Assert(failures, "Stale BET returns structured stale_state conflict with authoritative snapshot",
            !staleBet.Accepted && staleBet.Status == "stale_state" && staleBet.Error?.Code == "STALE_STATE"
            && staleBet.Snapshot is not null && staleBet.Snapshot.StateVersion == reserved.StateVersion);

        // Tab A deals -> version advances and round begins.
        var tabADeal = BuildCommand(Guid.NewGuid(), "deal", machine.Id, session.SessionId,
            reserved.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet, ["reservation_id"] = session.ReservationId!.Value },
            cabinetId: machine.Id);
        var dealt = await service.SubmitCabinetCommandAsync(userId, tabADeal, CancellationToken.None);
        var roundId = dealt.Snapshot?.Hand.RoundId ?? Guid.Empty;
        Assert(failures, "Tab A DEAL succeeds and starts round", dealt.Accepted && roundId != Guid.Empty);

        // Tab B tries stale DEAL with current version while round is active -> structured ROUND_CONFLICT + snapshot.
        var staleDeal = await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "deal", machine.Id, session.SessionId,
            dealt.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet },
            cabinetId: machine.Id), CancellationToken.None);
        Assert(failures, "DEAL while round is active returns structured stale_state ROUND_CONFLICT + snapshot",
            !staleDeal.Accepted && staleDeal.Status == "stale_state" && staleDeal.Error?.Code == "ROUND_CONFLICT"
            && staleDeal.Snapshot?.Hand.RoundId == roundId);

        // Tab B sends HOLD with wrong round_id -> structured stale_state ROUND_CONFLICT + snapshot.
        var staleHold = await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "hold", machine.Id, session.SessionId,
            dealt.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["round_id"] = Guid.NewGuid(), ["hold_indexes"] = new[] { 0, 1 } },
            cabinetId: machine.Id,
            roundId: Guid.NewGuid()), CancellationToken.None);
        Assert(failures, "Stale HOLD targeting wrong round returns structured stale_state + snapshot",
            !staleHold.Accepted && staleHold.Status == "stale_state" && staleHold.Error?.Code == "ROUND_CONFLICT"
            && staleHold.Snapshot?.Hand.RoundId == roundId);

        // Tab A draws -> round completes.
        var tabADraw = await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "draw", machine.Id, session.SessionId,
            dealt.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["round_id"] = roundId, ["hold_indexes"] = new[] { 0, 1 } },
            cabinetId: machine.Id,
            roundId: roundId), CancellationToken.None);
        Assert(failures, "Tab A DRAW succeeds", tabADraw.Accepted && tabADraw.Snapshot is not null);

        // Tab B sends stale DRAW (even with updated version) -> structured stale_state + authoritative snapshot, no double debit.
        var creditsAfterDraw = GetSession(store, userId, machine.Id).MachineCredits;
        var staleDraw = await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "draw", machine.Id, session.SessionId,
            tabADraw.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["round_id"] = roundId, ["hold_indexes"] = new[] { 2, 3 } },
            cabinetId: machine.Id,
            roundId: roundId), CancellationToken.None);
        Assert(failures, "Stale DRAW after completion returns structured stale_state conflict without double debit",
            !staleDraw.Accepted && staleDraw.Status == "stale_state" && staleDraw.Error?.Code == "ROUND_CONFLICT"
            && staleDraw.Snapshot is not null && GetSession(store, userId, machine.Id).MachineCredits == creditsAfterDraw);
    }

    private static async Task EnvelopeCabinetIdAndRoundIdAreValidatedAndHashedAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var service = CreateService(store);
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000022");
        SeedPlayer(store, userId, "cabinet-envelope", walletBalance: 500_000m, credit: 0m);
        var machine = store.Machines.Values.First(m => m.IsOpen);
        var session = await service.GetMachineSessionAsync(userId, machine.Id, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);

        // Mismatched cabinet_id vs machine_id rejected before mutation.
        var mismatchedCabinet = BuildCommand(Guid.NewGuid(), "cash_in", machine.Id, session.SessionId,
            snapshot.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["amount"] = 10_000m },
            cabinetId: machine.Id + 99);
        var rejected = await service.SubmitCabinetCommandAsync(userId, mismatchedCabinet, CancellationToken.None);
        Assert(failures, "Mismatched cabinet_id and machine_id should be rejected as INVALID_CABINET_ID",
            !rejected.Accepted && rejected.Error?.Code == "INVALID_CABINET_ID");

        // Supplying cabinet_id without machine_id resolves seamlessly.
        var viaCabinetId = BuildCommand(Guid.NewGuid(), "cash_in", 0, session.SessionId,
            snapshot.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["amount"] = 10_000m },
            cabinetId: machine.Id);
        var accepted = await service.SubmitCabinetCommandAsync(userId, viaCabinetId, CancellationToken.None);
        Assert(failures, "Command carrying cabinet_id alias should resolve to machine_id and succeed",
            accepted.Accepted && GetSession(store, userId, machine.Id).MachineCredits == 10_000m);
    }

    private static async Task TransientDatabaseConcurrencyRetryConvergesWithoutDuplicateDebitAsync(List<string> failures)
    {
        var store = new InMemoryDataStore();
        var flakyAdapter = new FlakyConcurrencyStoreAdapter(store, failTimes: 2);
        var service = new GameService(flakyAdapter, new DefaultEntropyGenerator(), new NullMachineStateCache(), new SpectatorTracker());
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000023");
        SeedPlayer(store, userId, "cabinet-db-retry", walletBalance: 500_000m, credit: 0m);
        var machine = store.Machines.Values.First(m => m.IsOpen);
        var session = await service.GetMachineSessionAsync(userId, machine.Id, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);

        flakyAdapter.ArmFailures();
        var command = BuildCommand(Guid.NewGuid(), "cash_in", machine.Id, session.SessionId,
            snapshot.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["amount"] = 25_000m },
            cabinetId: machine.Id);
        var result = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        Assert(failures, "Transient concurrent DB write failure should retry and converge with exactly one debit",
            result.Accepted
            && flakyAdapter.SimulatedFailures == 2
            && GetSession(store, userId, machine.Id).MachineCredits == 25_000m
            && store.Ledger.Count(row => row.UserId == userId) == 1);

        // Replay same command ID after simulated crash/retry -> duplicate receipt, zero second debit.
        var replay = await service.SubmitCabinetCommandAsync(userId, command, CancellationToken.None);
        Assert(failures, "Replaying command after DB retry recovery returns duplicate with zero second debit",
            replay.Accepted && replay.Status == "duplicate"
            && GetSession(store, userId, machine.Id).MachineCredits == 25_000m
            && store.Ledger.Count(row => row.UserId == userId) == 1);
    }

    private static async Task ExhaustedConcurrencyRetryAndExpiredReservationReturnStructured409ConflictAsync(List<string> failures)
    {
        // 1. Exhausted concurrent DB writes return structured stale_state CONCURRENT_WRITE_CONFLICT + snapshot (never 500).
        var store = new InMemoryDataStore();
        var flakyAdapter = new FlakyConcurrencyStoreAdapter(store, failTimes: 3);
        var service = new GameService(flakyAdapter, new DefaultEntropyGenerator(), new NullMachineStateCache(), new SpectatorTracker());
        var userId = Guid.Parse("22000000-0000-0000-0000-000000000024");
        SeedPlayer(store, userId, "cabinet-db-exhausted", walletBalance: 500_000m, credit: 0m);
        var machine = store.Machines.Values.First(m => m.IsOpen);
        var session = await service.GetMachineSessionAsync(userId, machine.Id, CancellationToken.None);
        var snapshot = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);

        flakyAdapter.ArmFailures();
        var exhausted = await service.SubmitCabinetCommandAsync(userId, BuildCommand(
            Guid.NewGuid(), "cash_in", machine.Id, session.SessionId,
            snapshot.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["amount"] = 10_000m }, cabinetId: machine.Id), CancellationToken.None);
        Assert(failures, "Exhausted concurrent write retries return structured stale_state CONCURRENT_WRITE_CONFLICT with snapshot",
            !exhausted.Accepted && exhausted.Status == "stale_state"
            && exhausted.Error?.Code == "CONCURRENT_WRITE_CONFLICT"
            && exhausted.Snapshot is not null);

        // 2. Expired reservation on DEAL returns structured stale_state RESERVATION_CONFLICT + released credits in snapshot.
        var store2 = new InMemoryDataStore();
        var service2 = CreateService(store2);
        var user2 = Guid.Parse("22000000-0000-0000-0000-000000000025");
        SeedPlayer(store2, user2, "cabinet-expired-res", walletBalance: 500_000m, credit: 0m);
        var machine2 = store2.Machines.Values.First(m => m.IsOpen);
        await service2.CashInAsync(user2, machine2.Id, 20_000m, CancellationToken.None);
        var session2 = GetSession(store2, user2, machine2.Id);
        var snap2 = await service2.GetCabinetSnapshotAsync(user2, machine2.Id, CancellationToken.None);
        var reserved = await service2.SubmitCabinetCommandAsync(user2, BuildCommand(
            Guid.NewGuid(), "reserve_stake", machine2.Id, session2.SessionId,
            snap2.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine2.MinBet }, cabinetId: machine2.Id), CancellationToken.None);
        var expiredReservationId = session2.ReservationId!.Value;
        session2.ReservationExpiresUtc = DateTime.UtcNow.AddSeconds(-5);
        await new InMemoryDataStoreAdapter(store2).UpdateMachineSessionAsync(session2);

        var staleDealCmd = BuildCommand(
            Guid.NewGuid(), "deal", machine2.Id, session2.SessionId,
            reserved.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine2.MinBet, ["reservation_id"] = expiredReservationId },
            cabinetId: machine2.Id);
        var expiredDeal = await service2.SubmitCabinetCommandAsync(user2, staleDealCmd, CancellationToken.None);
        Assert(failures, "Expired reservation DEAL returns structured stale_state RESERVATION_CONFLICT with refunded credits",
            !expiredDeal.Accepted && expiredDeal.Status == "stale_state"
            && expiredDeal.Error?.Code == "RESERVATION_CONFLICT"
            && expiredDeal.Snapshot is not null
            && expiredDeal.Snapshot.Credits.MachineCredits == "20000");

        // 3. Replaying the same rejected stale command returns duplicate with RESERVATION_CONFLICT code (mapped to HTTP 409) and fresh snapshot.
        var replayedStale = await service2.SubmitCabinetCommandAsync(user2, staleDealCmd, CancellationToken.None);
        Assert(failures, "Replaying a rejected stale_state command returns duplicate rejection with conflict error code and fresh snapshot",
            !replayedStale.Accepted && replayedStale.Status == "duplicate"
            && replayedStale.Error?.Code == "RESERVATION_CONFLICT"
            && replayedStale.Snapshot is not null);

        // 4. Negative cabinet_id is rejected as INVALID_CABINET_ID and malformed reservation_id returns structured rejection (not 500).
        var negativeCab = await service2.SubmitCabinetCommandAsync(user2, BuildCommand(
            Guid.NewGuid(), "cash_in", machine2.Id, session2.SessionId,
            replayedStale.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["amount"] = 1000m }, cabinetId: -5), CancellationToken.None);
        Assert(failures, "Negative cabinet_id must fail validation with INVALID_CABINET_ID",
            !negativeCab.Accepted && negativeCab.Error?.Code == "INVALID_CABINET_ID");

        var badRes = await service2.SubmitCabinetCommandAsync(user2, BuildCommand(
            Guid.NewGuid(), "deal", machine2.Id, session2.SessionId,
            replayedStale.StateVersion, Guid.NewGuid().ToString("N"),
            new Dictionary<string, object?> { ["bet_amount"] = machine2.MinBet, ["reservation_id"] = "not-a-guid" },
            cabinetId: machine2.Id), CancellationToken.None);
        Assert(failures, "Malformed reservation_id must return structured rejected error instead of throwing 500",
            !badRes.Accepted && badRes.Status == "rejected" && badRes.Snapshot is not null);
    }

    private static CabinetCommandDto BuildCommand(
        Guid commandId,
        string type,
        int machineId,
        Guid sessionId,
        long expectedStateVersion,
        string idempotencyKey,
        IReadOnlyDictionary<string, object?> payload,
        int? cabinetId = null,
        Guid? roundId = null)
        => new(
            MessageType: "cabinet_command",
            SchemaVersion: "cabinet.v1",
            CommandId: commandId,
            CommandType: type,
            SessionId: sessionId,
            MachineId: machineId,
            ExpectedStateVersion: expectedStateVersion,
            IdempotencyKey: idempotencyKey,
            ClientSequenceNumber: 1,
            SentAtUtc: DateTime.UtcNow,
            Payload: payload,
            Timestamp: DateTime.UtcNow,
            CabinetId: cabinetId,
            RoundId: roundId);

    private static MachineSessionState GetSession(InMemoryDataStore store, Guid userId, int machineId)
        => store.MachineSessions.Values.First(session => session.UserId == userId && session.MachineId == machineId);

    private static GameService CreateService(InMemoryDataStore store, IEntropyGenerator? entropy = null, IMachineStateCache? cache = null)
        => new(new InMemoryDataStoreAdapter(store), entropy ?? new DefaultEntropyGenerator(), cache ?? new NullMachineStateCache(), new SpectatorTracker());

    private static void SeedPlayer(InMemoryDataStore store, Guid userId, string username, decimal walletBalance, decimal credit)
    {
        var user = new User
        {
            Id = userId,
            Username = username,
            PhoneNumber = $"+961{Math.Abs(username.GetHashCode()):0000000}",
            PasswordHash = "test-hash",
            IsOtpVerified = true,
            Role = "Player"
        };

        store.Profiles[userId] = user;
        store.Users[userId] = user;
        store.MemberProfiles[userId] = new MemberProfile
        {
            UserId = userId,
            Username = username,
            DisplayName = username,
            Email = $"{username}@lucky5.local",
            PhoneNumber = user.PhoneNumber,
            WalletBalance = walletBalance,
            Credit = credit,
            LastSeenUtc = DateTime.UtcNow
        };
    }

    private sealed class NullMachineStateCache : IMachineStateCache
    {
        public Task<ActiveRoundStateDto?> GetActiveRoundAsync(Guid userId, int machineId) => Task.FromResult<ActiveRoundStateDto?>(null);
        public void SetActiveRound(Guid userId, int machineId, ActiveRoundStateDto? dto) { }
        public void InvalidateActiveRound(Guid userId, int machineId) { }
        public Task<MachineSessionDto?> GetMachineSessionAsync(Guid userId, int machineId) => Task.FromResult<MachineSessionDto?>(null);
        public void SetMachineSession(Guid userId, int machineId, MachineSessionDto dto) { }
        public void InvalidateMachineSession(Guid userId, int machineId) { }
    }

    private sealed class FlakyConcurrencyStoreAdapter(InMemoryDataStore store, int failTimes)
        : InMemoryDataStoreAdapter(store), Lucky5.Application.Interfaces.IDataStore
    {
        private int _remainingFailures;
        public int SimulatedFailures { get; private set; }
        public void ArmFailures() => _remainingFailures = failTimes;

        public bool IsConcurrentWrite(Exception exception) => exception is SimulatedConcurrencyException;

        public Task<T> ExecuteAtomicallyAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        {
            if (_remainingFailures > 0)
            {
                _remainingFailures--;
                SimulatedFailures++;
                throw new SimulatedConcurrencyException();
            }
            return operation();
        }
    }

    private sealed class SimulatedConcurrencyException : Exception;

    private static void Assert(List<string> failures, string message, bool condition)
    {
        if (!condition)
        {
            failures.Add(message);
        }
    }
}
