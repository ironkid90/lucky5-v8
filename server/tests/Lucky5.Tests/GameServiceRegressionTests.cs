namespace Lucky5.Tests;

using System.Reflection;
using System.Threading;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Interfaces;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Persistence;
using Lucky5.Infrastructure.Services;
using Moq;

public static class GameServiceRegressionTests
{
	public static async Task RunAsync(List<string> failures)
	{
		await FourOfAKindSlotIsCapturedAtomicallyAtDealAsync(failures);
		await JackpotSnapshotsExposeAuthoritativeMachineIdentityAsync(failures);
		await ZeroCreditClosedSessionIsNormalizedOnReadAsync(failures);
		await MachineCloseCashOutAllowsContinuingNewSessionAsync(failures);
		await DoubleUpCardsExposeCanonicalShortSuitCardIdsAsync(failures);
		await MachineSessionCashOutEligibilityFollowsRulesAsync(failures);
		await CashOutRejectsBelowThresholdWhenMachineIsNotClosedAsync(failures);
		await CompletedButUnsettledRoundRemainsRecoverableAsync(failures);
		await GetActiveRoundRestoresDealtPhaseAsync(failures);
		await GetActiveRoundKeepsDrawnStateUntilPayoutSettledAsync(failures);
		await GetActiveRoundRestoresActiveDoubleUpPhaseAsync(failures);
		await AceWinningBasePayoutDoesNotApplyExtraMultiplierAsync(failures);
		await StartDoubleUpUsesAlreadyAceMultipliedWinAmountAsync(failures);
		await StartDoubleUpIsIdempotentForAnActiveSessionAsync(failures);
		await ConcurrentDoubleUpStartsAreSerializedAsync(failures);
		await ClosedMachineCashOutIsIdempotentAsync(failures);
		await PlayerResetAfterClosePreservesClosedSessionUntilExplicitCashOutAsync(failures);
		await PlayerResetAfterCloseKeepsCachedClosedSessionAsync(failures);
		await PlayerResetBlocksRecoverableRoundAsync(failures);
		await PlayerLobbyExposesWalletMachineSessionAndActiveRoundAsync(failures);
		await AdminDashboardAndDetailsExposeOperationalStateAsync(failures);
		await AdminResetBlocksRecoverableRoundsAsync(failures);
		await AdminResetAllowsClosedSessionsWithoutActiveRoundsAsync(failures);
		await CabinetSnapshotExposesAutoHoldAdviceAsync(failures);
		await MachineStakeConfigurationsAndSingleDealChargeAsync(failures);
	}

	private static async Task MachineStakeConfigurationsAndSingleDealChargeAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var expected = new[] { (2500m, 5000m), (5000m, 10000m), (10000m, 20000m) };
		foreach (var machine in store.Machines.Values.OrderBy(machine => machine.Id))
		{
			var pair = expected[machine.Id - 1];
			Assert(failures, $"Machine {machine.Id} should expose the configured stake range.", machine.MinBet == pair.Item1 && machine.MaxBet == pair.Item2);
		}

		var userId = Guid.Parse("25000000-0000-0000-0000-000000000001");
		SeedPlayer(store, userId, "stake-reservation", 500_000m);
		var stakeMachine = store.Machines[1];
		await service.CashInAsync(userId, stakeMachine.Id, 200_000m, CancellationToken.None);
		var before = await service.GetMachineSessionAsync(userId, stakeMachine.Id, CancellationToken.None);
		var deal = await service.DealAsync(userId, new DealRequest(stakeMachine.Id, stakeMachine.MinBet), CancellationToken.None);
		var after = await service.GetMachineSessionAsync(userId, stakeMachine.Id, CancellationToken.None);
		Assert(failures, "The first ramp stake should be consumed by the authoritative deal exactly once.", after.MachineCredits == before.MachineCredits - stakeMachine.MinBet);
		Assert(failures, "The authoritative deal should report the post-charge machine credits.", deal.MachineCreditsAfterBet == after.MachineCredits);
		var betEntries = store.WalletLedger.Count(entry => entry.UserId == userId && entry.TransactionType == "Bet" && entry.ReferenceId == deal.RoundId.ToString("N"));
		Assert(failures, "A deal should create one Bet ledger entry, not a second client-side charge.", betEntries == 1);
	}

	private static async Task JackpotSnapshotsExposeAuthoritativeMachineIdentityAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var machine = store.Machines.Values.First(candidate => candidate.IsOpen);

		store.MachineLedgers.TryRemove(machine.Id, out _);

		var jackpots = await service.ChangeJackpotRankAsync(machine.Id, 13, CancellationToken.None);
		store.MachineLedgers.TryGetValue(machine.Id, out var ledger);

		Assert(
			failures,
			"In-memory machine seed data should define authoritative serial, serie, and variant state values.",
			!string.IsNullOrWhiteSpace(machine.MachineSerial)
			&& !string.IsNullOrWhiteSpace(machine.MachineSerie)
			&& !string.IsNullOrWhiteSpace(machine.VariantState));

		Assert(
			failures,
			"ChangeJackpotRankAsync should expose authoritative machine identity from the jackpot snapshot DTO instead of deriving it from jackpot totals.",
			string.Equals(jackpots.MachineSerial, machine.MachineSerial, StringComparison.Ordinal)
			&& string.Equals(jackpots.MachineSerie, machine.MachineSerie, StringComparison.Ordinal)
			&& string.Equals(jackpots.MachineKent, machine.VariantState.Contains("MachineKent") ? System.Text.Json.JsonDocument.Parse(machine.VariantState).RootElement.GetProperty("MachineKent").GetString() : string.Empty, StringComparison.Ordinal));

		Assert(
			failures,
			"Machine ledger initialization should copy authoritative machine identity from the machine source when a ledger is created on demand.",
			ledger is not null
			&& string.Equals(ledger.MachineSerial, machine.MachineSerial, StringComparison.Ordinal)
			&& string.Equals(ledger.MachineSerie, machine.MachineSerie, StringComparison.Ordinal)
			&& string.Equals(ledger.MachineKent, machine.VariantState.Contains("MachineKent") ? System.Text.Json.JsonDocument.Parse(machine.VariantState).RootElement.GetProperty("MachineKent").GetString() : string.Empty, StringComparison.Ordinal));
	}

	private static async Task ZeroCreditClosedSessionIsNormalizedOnReadAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store, cache: new InMemoryMachineStateCache(new MachineCacheTtlOptions()));
		var userId = Guid.Parse("21000000-0000-0000-0000-000000000001");

		SeedPlayer(store, userId, "stale-zero-credit", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 0m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		var normalized = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);

		Assert(
			failures,
			"Zero-credit closed sessions should reopen on read instead of trapping the player in a stale close state.",
			normalized.MachineCredits == 0m && normalized.TotalCashIn == 0m && !normalized.IsMachineClosed && !normalized.CanCashOut);
	}

	private static async Task MachineCloseCashOutAllowsContinuingNewSessionAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store, cache: new InMemoryMachineStateCache(new MachineCacheTtlOptions()));
		var userId = Guid.Parse("21000000-0000-0000-0000-000000000002");

		SeedPlayer(store, userId, "close-cashout-continue", 500_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 40_000_000m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		_ = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);

		var closedCashInBlocked = false;
		try
		{
			await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("Machine is closed", StringComparison.Ordinal))
		{
			closedCashInBlocked = true;
		}

		Assert(
			failures,
			"Cash-in should be blocked while a closed machine still has credits waiting for explicit cash-out.",
			closedCashInBlocked);

		var cashout = await service.CashOutAsync(userId, machineId, CancellationToken.None);

		Assert(
			failures,
			"Cash-out after a 40M close should drain machine credits, clear close state, and clear the cash-in threshold.",
			cashout.MachineCredits == 0m && cashout.TotalCashIn == 0m && !cashout.IsMachineClosed && !cashout.CanCashOut);

		var continued = await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);
		var resumed = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);

		Assert(
			failures,
			"After cashing out a closed machine, the next cash-in should start a fresh playable machine session.",
			continued.MachineCredits == 200_000m && continued.TotalCashIn == 200_000m && !continued.IsMachineClosed);
		Assert(
			failures,
			"Session reads after a post-close cash-out should reflect the fresh cash-in state instead of stale closed-session cache.",
			resumed.MachineCredits == 200_000m && resumed.TotalCashIn == 200_000m && !resumed.IsMachineClosed);
	}

	private static async Task FourOfAKindSlotIsCapturedAtomicallyAtDealAsync(List<string> failures)
	{
		using var seedRequested = new ManualResetEventSlim(false);
		using var mutationApplied = new ManualResetEventSlim(false);
		using var releaseMutation = new ManualResetEventSlim(false);

		const ulong fixedSeed = 0UL;
		const int mutatedSlot = 0;
		var expectedSlot = 1 - (int)(fixedSeed % 2);

		var store = new InMemoryDataStore();
		var service = CreateService(store, entropy: new SignalingEntropyGenerator(fixedSeed, seedRequested));

		var userId = Guid.Parse("10000000-0000-0000-0000-000000000001");
		SeedPlayer(store, userId, "slot-race", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var minBet = store.Machines[machineId].MinBet;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var mutationTask = Task.Run(() =>
		{
			if (!seedRequested.Wait(TimeSpan.FromSeconds(5)))
			{
				return;
			}

			lock (store.LedgerSync)
			{
				store.MachineLedgers[machineId].ActiveFourOfAKindSlot = mutatedSlot;
				mutationApplied.Set();
				releaseMutation.Wait(TimeSpan.FromSeconds(5));
			}
		});

		var dealTask = Task.Run(() => service.DealAsync(userId, new DealRequest(machineId, minBet), CancellationToken.None));

		if (!mutationApplied.Wait(TimeSpan.FromSeconds(5)))
		{
			failures.Add("Regression test setup failed to interleave the Four-of-a-Kind slot mutation during deal.");
			releaseMutation.Set();
			await mutationTask;
			await dealTask;
			return;
		}

		releaseMutation.Set();

		var deal = await dealTask;
		await mutationTask;

		var round = store.ActiveRounds[deal.RoundId];
		if (round.ActiveFourOfAKindSlotAtDeal != expectedSlot)
		{
			failures.Add($"Four-of-a-Kind slot should stay at the deal-time value {expectedSlot}, but was captured as {round.ActiveFourOfAKindSlotAtDeal} after a concurrent ledger mutation.");
		}
	}

	private static async Task CabinetSnapshotExposesAutoHoldAdviceAsync(List<string> failures)
	{
		for (ulong seed = 0; seed < 256; seed++)
		{
			var store = new InMemoryDataStore();
			var service = CreateService(store, entropy: new FixedEntropyGenerator(seed));
			var userId = Guid.Parse("23000000-0000-0000-0000-000000000001");
			SeedPlayer(store, userId, $"cabinet-auto-hold-{seed}", 2_000_000m);

			var machine = store.Machines.Values.First(candidate => candidate.IsOpen);
			await service.CashInAsync(userId, machine.Id, 200_000m, CancellationToken.None);
			var deal = await service.DealAsync(userId, new DealRequest(machine.Id, machine.MinBet), CancellationToken.None);
			if (deal.AdvisedHolds is null || deal.AdvisedHolds.Length == 0)
			{
				continue;
			}

			var snapshot = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);
			var snapshotAdvice = snapshot.Hand.AdvisedHolds?.ToArray() ?? [];

			Assert(
				failures,
				"Cabinet snapshots in hold state should expose clean-room auto-hold advice instead of an empty/manual-only hold list.",
				snapshot.GameState == "hold"
				&& snapshot.Hand.HeldIndexes.Count == 0
				&& snapshotAdvice.SequenceEqual(deal.AdvisedHolds));
			return;
		}

		failures.Add("Cabinet auto-hold regression setup could not find a deterministic advised-hold seed.");
	}

	private static async Task MachineSessionCashOutEligibilityFollowsRulesAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000001");

		SeedPlayer(store, userId, "cashout-rules", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var sessionDto = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"Machine session should not be cash-out eligible before reaching the 2x threshold or a machine-close event.",
			!sessionDto.CanCashOut);

		var session = GetSession(store, userId, machineId);
		session.MachineCredits = 400_000m;
		session.LastUpdatedUtc = DateTime.UtcNow;

		sessionDto = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"Machine session should become cash-out eligible once credits reach the documented 2x threshold.",
			sessionDto.CanCashOut);

		session.MachineCredits = 250_000m;
		session.IsMachineClosed = true;
		session.LastUpdatedUtc = DateTime.UtcNow;

		sessionDto = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"Machine session should remain cash-out eligible after a machine-close event even if credits fall below the 2x threshold.",
			sessionDto.CanCashOut);
	}

	private static async Task CashOutRejectsBelowThresholdWhenMachineIsNotClosedAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000002");

		SeedPlayer(store, userId, "cashout-blocked", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var blocked = false;
		try
		{
			await service.CashOutAsync(userId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("only available", StringComparison.Ordinal))
		{
			blocked = true;
		}

		Assert(
			failures,
			"CashOutAsync should reject sessions that are below the 2x threshold and not machine-closed.",
			blocked);
	}

	private static async Task CompletedButUnsettledRoundRemainsRecoverableAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000003");

		SeedPlayer(store, userId, "recover-drawn", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000001"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			CleanRoomState = CreateState(
				RoundPhase.Drawn,
				RoundState.Evaluate,
				["AS", "AD", "8C", "8H", "2S"])
		};

		store.ActiveRounds[round.RoundId] = round;

		var active = await service.GetActiveRoundAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"GetActiveRoundAsync should return completed-but-unsettled winning rounds so refresh/reconnect can restore them.",
			active is not null);

		if (active is null)
		{
			return;
		}

		Assert(
			failures,
			"Recoverable winning rounds should hydrate as Drawn.",
			string.Equals(active.Phase, "Drawn", StringComparison.Ordinal));
		Assert(
			failures,
			"Recoverable drawn rounds should preserve the pending win amount.",
			active.PendingWinAmount == round.WinAmount);
	}

	private static async Task GetActiveRoundRestoresDealtPhaseAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000004");

		SeedPlayer(store, userId, "recover-dealt", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var dealt = CreateState(
			RoundPhase.Dealt,
			RoundState.Deal5,
			["AS", "KD", "QH", "JC", "10S"],
			held: [true, false, true, false, true]);

		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000002"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = dealt.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = dealt.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			IsCompleted = false,
			IsPayoutSettled = false,
			CleanRoomState = dealt
		};

		store.ActiveRounds[round.RoundId] = round;

		var active = await service.GetActiveRoundAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"GetActiveRoundAsync should restore dealt rounds during reconnect hydration.",
			active is not null);

		if (active is null)
		{
			return;
		}

		Assert(
			failures,
			"Reconnect hydration should report a dealt round as phase 'Dealt'.",
			string.Equals(active.Phase, "Dealt", StringComparison.Ordinal));
		Assert(
			failures,
			"Reconnect hydration should preserve held indexes for dealt rounds.",
			active.HeldIndexes.SequenceEqual([0, 2, 4]));
	}

	private static async Task GetActiveRoundKeepsDrawnStateUntilPayoutSettledAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000005");

		SeedPlayer(store, userId, "reconnect-drawn", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var drawn = CreateState(
			RoundPhase.Drawn,
			RoundState.Evaluate,
			["AH", "AD", "8C", "8H", "2S"]);

		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000003"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = store.Machines[machineId].MinBet,
			InitialCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			CleanRoomState = drawn
		};

		store.ActiveRounds[round.RoundId] = round;

		var active = await service.GetActiveRoundAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"GetActiveRoundAsync should keep a drawn round available until the payout is settled.",
			active is not null);

		if (active is null)
		{
			return;
		}

		Assert(
			failures,
			"Reconnect hydration should report a drawn round as phase 'Drawn'.",
			string.Equals(active.Phase, "Drawn", StringComparison.Ordinal));
		Assert(
			failures,
			"Reconnect hydration should preserve the pending win amount for drawn rounds.",
			active.PendingWinAmount == round.WinAmount);
	}

	private static async Task GetActiveRoundRestoresActiveDoubleUpPhaseAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000006");

		SeedPlayer(store, userId, "reconnect-doubleup", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var drawn = CreateState(
			RoundPhase.Drawn,
			RoundState.Evaluate,
			["AH", "AD", "8C", "8H", "2S"]);
		var duSession = Lucky5DoubleUpEngine.CreateSessionFromDeck(
			seedRoot: 0xD0B1EUL,
			deck: FiveCardDrawEngine.ParseCards(["9H", "AS", "4C", "2D"]),
			openingAmount: 10_000,
			machineCreditBaseline: 500_000);
		duSession = duSession with
		{
			CurrentBoardCards = FiveCardDrawEngine.ParseCards(["2H", "KS", "3D", "KD", "2C"]),
			CurrentBoardComplete = true,
			BoardHandRank = HandCategory.TwoPair,
			LastBoardBonusAmount = 10_000,
			BoardBonusTotal = 10_000,
			LastResolvedBoardSlotIndex = 5
		};

		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000004"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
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

		var active = await service.GetActiveRoundAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"GetActiveRoundAsync should restore active double-up sessions during reconnect hydration.",
			active is not null);

		if (active is null)
		{
			return;
		}

		Assert(
			failures,
			"Reconnect hydration should report an in-progress double-up as phase 'DoubleUp'.",
			string.Equals(active.Phase, "DoubleUp", StringComparison.Ordinal));
		Assert(
			failures,
			"Reconnect hydration should preserve the current double-up amount.",
			active.DoubleUpSession is not null && active.DoubleUpSession.CurrentAmount == duSession.CurrentAmount);
		Assert(
			failures,
			"Reconnect hydration should preserve the current double-up board bonus state for paytable highlighting.",
			active.DoubleUpSession is not null
			&& active.DoubleUpSession.BoardHandRank == HandCategory.TwoPair.ToString()
			&& active.DoubleUpSession.BoardBonusAmount == 10_000m
			&& active.DoubleUpSession.CurrentBonusAmount == 10_000m
			&& active.DoubleUpSession.SlotIndex == 5);
	}

	private static async Task AceWinningBasePayoutDoesNotApplyExtraMultiplierAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000022");

		SeedPlayer(store, userId, "ace-no-extra-multiplier", 2_000_000m);
		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var dealt = CreateState(RoundPhase.Dealt, RoundState.Hold, ["AS", "AD", "8C", "8H", "2S"]);
		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000022"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = dealt.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = dealt.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			CleanRoomState = dealt,
			RoundEntropySeed = 0xACEUL,
			ActiveFourOfAKindSlotAtDeal = 0
		};
		store.ActiveRounds[round.RoundId] = round;

		var draw = await service.DrawAsync(userId, new DrawRequest(round.RoundId, [0, 1, 2, 3, 4]), CancellationToken.None);

		var ledger = store.MachineLedgers[machineId];
		var expectedScaledTwoPair = Math.Round(20_000m * ledger.LastPayoutScale, MidpointRounding.AwayFromZero);

		Assert(
			failures,
			$"Ace-including two-pair should not receive the removed base-game 2x Ace multiplier; actual hand={draw.HandRank}, win={draw.WinAmount}, expectedScaledTwoPair={expectedScaledTwoPair}, scale={ledger.LastPayoutScale}, aceMultiplier={round.AceMultiplier}, fired={round.AceMultiplierFired}, aceCard={(round.AceCard?.Code ?? "null")}",
			draw.HandRank == "TwoPair"
			&& draw.WinAmount == expectedScaledTwoPair
			&& round.AceMultiplier == 1
			&& !round.AceMultiplierFired
			&& round.AceCard is null);
	}

	private static async Task StartDoubleUpUsesAlreadyAceMultipliedWinAmountAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000021");

		SeedPlayer(store, userId, "ace-du-start", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var drawn = CreateState(
			RoundPhase.Drawn,
			RoundState.Evaluate,
			["AS", "AD", "8C", "8H", "2S"]);
		const int aceMultipliedWin = 20_000;
		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000021"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			HandRank = "TwoPair",
			WinAmount = aceMultipliedWin,
			OriginalWinAmount = aceMultipliedWin,
			IsCompleted = true,
			IsPayoutSettled = false,
			DoubleUpOffered = true,
			CleanRoomState = drawn,
			RoundEntropySeed = 0xA5EUL,
			AceCard = CleanRoomCard.FromCode("AS").ToLegacyPokerCard(),
			AceMultiplier = 2,
			AceMultiplierFired = true
		};

		store.ActiveRounds[round.RoundId] = round;

		var started = await service.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);
		var saved = store.ActiveRounds[round.RoundId];

		Assert(
			failures,
			"Starting double-up after an Ace-multiplied win should use the stored WinAmount once, not apply the Ace multiplier a second time.",
			started.CurrentAmount == aceMultipliedWin
			&& saved.DoubleUpSession is not null
			&& saved.DoubleUpSession.CurrentAmount == aceMultipliedWin);
	}

	private static async Task StartDoubleUpIsIdempotentForAnActiveSessionAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000023");

		SeedPlayer(store, userId, "idempotent-du-start", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await service.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var drawn = CreateState(
			RoundPhase.Drawn,
			RoundState.Evaluate,
			["AS", "AD", "8C", "8H", "2S"]);
		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000023"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			DoubleUpOffered = true,
			CleanRoomState = drawn,
			RoundEntropySeed = 0xD00DUL,
			AceCard = CleanRoomCard.FromCode("AS").ToLegacyPokerCard(),
			AceMultiplier = 2,
			AceMultiplierFired = true
		};
		store.ActiveRounds[round.RoundId] = round;

		_ = await service.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);
		var switched = await service.SwitchDealerAsync(userId, round.RoundId, CancellationToken.None);
		var progressedSession = store.ActiveRounds[round.RoundId].DoubleUpSession;
		var secondStart = await service.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);
		var retriedSession = store.ActiveRounds[round.RoundId].DoubleUpSession;

		Assert(
			failures,
			"Repeated double-up start requests must preserve the active session instead of replacing its authoritative deck or dealer.",
			progressedSession is not null
			&& retriedSession is not null
			&& progressedSession.DealerIndex > 0
			&& progressedSession.DealerIndex == retriedSession.DealerIndex
			&& switched.CurrentAmount == secondStart.CurrentAmount
			&& switched.DealerCard?.Code == secondStart.DealerCard?.Code
			&& secondStart.AceCard
			&& secondStart.AceMultiplier == 2
			&& secondStart.AceMultiplierFired);
	}

	private static async Task ConcurrentDoubleUpStartsAreSerializedAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var setupService = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000024");

		SeedPlayer(store, userId, "concurrent-du-start", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		await setupService.CashInAsync(userId, machineId, 200_000m, CancellationToken.None);

		var drawn = CreateState(
			RoundPhase.Drawn,
			RoundState.Evaluate,
			["AS", "AD", "8C", "8H", "2S"]);
		var round = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000024"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			FinalCards = drawn.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			DoubleUpOffered = true,
			CleanRoomState = drawn,
			RoundEntropySeed = 0xBEEFUL
		};
		store.ActiveRounds[round.RoundId] = round;

		var (gatedStore, readGate) = RoundReadGateDataStore.Create(new InMemoryDataStoreAdapter(store));
		var firstService = new GameService(gatedStore, new DefaultEntropyGenerator(), new NullMachineStateCache(), new SpectatorTracker());
		var secondService = new GameService(gatedStore, new DefaultEntropyGenerator(), new NullMachineStateCache(), new SpectatorTracker());
		var firstStart = firstService.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);

		if (await Task.WhenAny(readGate.FirstRoundRead, Task.Delay(TimeSpan.FromSeconds(5))) != readGate.FirstRoundRead)
		{
			failures.Add("Regression test setup failed to pause the first concurrent double-up start.");
			readGate.ReleaseFirstRoundRead();
			await firstStart;
			return;
		}

		var secondStart = secondService.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);
		var concurrentRead = await Task.WhenAny(readGate.SecondRoundRead, Task.Delay(TimeSpan.FromMilliseconds(250)));
		if (concurrentRead == readGate.SecondRoundRead)
		{
			failures.Add("Concurrent double-up starts must wait before reading and creating a session for the same round.");
		}

		readGate.ReleaseFirstRoundRead();
		var starts = await Task.WhenAll(firstStart, secondStart);
		var saved = store.ActiveRounds[round.RoundId].DoubleUpSession;

		Assert(
			failures,
			"Concurrent double-up starts must return the same persisted dealer and amount.",
			saved is not null
			&& starts[0].DealerCard?.Code == saved.DealerCard.Code
			&& starts[1].DealerCard?.Code == saved.DealerCard.Code
			&& starts[0].CurrentAmount == saved.CurrentAmount
			&& starts[1].CurrentAmount == saved.CurrentAmount);
	}

	private static async Task ClosedMachineCashOutIsIdempotentAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000007");

		SeedPlayer(store, userId, "idempotent-cashout", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 1_000_000m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		var walletBefore = store.MemberProfiles[userId].WalletBalance;
		var first = await service.CashOutAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"First cash-out should fully drain machine credits and reopen the closed session.",
			first.MachineCredits == 0m && !first.IsMachineClosed);
		Assert(
			failures,
			"First cash-out should return the drained amount to the wallet.",
			first.WalletBalance == walletBefore + 1_000_000m);

		var threw = false;
		MachineSessionDto? second = null;
		try
		{
			second = await service.CashOutAsync(userId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException)
		{
			threw = true;
		}

		Assert(
			failures,
			"Repeated cash-out on an already drained closed session should be idempotent and not throw.",
			!threw);
		Assert(
			failures,
			"Repeated cash-out on an already drained closed session should leave the session drained.",
			second is not null && second.MachineCredits == 0m && !second.IsMachineClosed && second.WalletBalance == first.WalletBalance);
	}

	private static async Task PlayerResetAfterClosePreservesClosedSessionUntilExplicitCashOutAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000008");

		SeedPlayer(store, userId, "player-reset", 500_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		store.MachineLedgers[machineId].CapitalIn = 900_000m;
		store.MachineLedgers[machineId].CapitalOut = 700_000m;

		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 40_000_000m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			CounterplayScore = 3,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		var walletBefore = store.MemberProfiles[userId].WalletBalance;
		var resetBlocked = false;
		try
		{
			await service.ResetMachineAsync(userId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("Cash out machine credits", StringComparison.Ordinal))
		{
			resetBlocked = true;
		}

		Assert(
			failures,
			"Player machine reset after close should require explicit cash-out instead of auto-cashing-out the closed balance.",
			resetBlocked && store.MemberProfiles[userId].WalletBalance == walletBefore);
		Assert(
			failures,
			"Player machine reset after close should preserve the closed machine session until explicit cash-out.",
			store.MachineSessions.Values.Any(existing => existing.SessionId == session.SessionId && existing.IsMachineClosed && existing.MachineCredits == 40_000_000m));
		Assert(
			failures,
			"Player machine reset should preserve the machine ledger because machine close is gameplay state, not a hidden ledger reset.",
			store.MachineLedgers[machineId].CapitalIn == 900_000m && store.MachineLedgers[machineId].CapitalOut == 700_000m);

		var cashout = await service.CashOutAsync(userId, machineId, CancellationToken.None);
		Assert(
			failures,
			"Explicit cash-out after a blocked player reset should still drain and reopen the machine session.",
			cashout.MachineCredits == 0m && !cashout.IsMachineClosed && cashout.WalletBalance == walletBefore + 40_000_000m);
	}

	private static async Task PlayerResetAfterCloseKeepsCachedClosedSessionAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store, cache: new InMemoryMachineStateCache(new MachineCacheTtlOptions()));
		var userId = Guid.Parse("21000000-0000-0000-0000-000000000003");

		SeedPlayer(store, userId, "cached-player-reset", 500_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 40_000_000m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		_ = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);
		var resetBlocked = false;
		try
		{
			await service.ResetMachineAsync(userId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("Cash out machine credits", StringComparison.Ordinal))
		{
			resetBlocked = true;
		}

		var preservedSession = await service.GetMachineSessionAsync(userId, machineId, CancellationToken.None);

		Assert(
			failures,
			"Player reset should preserve cached closed-session state instead of creating a fresh open machine session.",
			resetBlocked && preservedSession.SessionId == session.SessionId && preservedSession.MachineCredits == 40_000_000m && preservedSession.TotalCashIn == 1_000_000m && preservedSession.IsMachineClosed);
	}

	private static async Task PlayerResetBlocksRecoverableRoundAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000009");

		SeedPlayer(store, userId, "blocked-reset", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		store.ActiveRounds[Guid.Parse("30000000-0000-0000-0000-000000000005")] = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000005"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			CleanRoomState = CreateState(RoundPhase.Drawn, RoundState.Evaluate, ["AS", "AD", "8C", "8H", "2S"])
		};

		var blocked = false;
		try
		{
			await service.ResetMachineAsync(userId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("active round", StringComparison.Ordinal))
		{
			blocked = true;
		}

		Assert(
			failures,
			"Player machine reset should reject recoverable rounds instead of silently discarding them.",
			blocked);
	}

	private static async Task AdminResetBlocksRecoverableRoundsAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var adminService = CreateAdminService(store);
		var adminId = Guid.Parse("20000000-0000-0000-0000-000000000010");
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000011");

		SeedPlayer(store, adminId, "recover-admin", 500_000m, role: "Admin");
		SeedPlayer(store, userId, "recoverable-round", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		store.ActiveRounds[Guid.Parse("30000000-0000-0000-0000-000000000006")] = new GameRound
		{
			RoundId = Guid.Parse("30000000-0000-0000-0000-000000000006"),
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			HandRank = "FullHouse",
			WinAmount = 60_000m,
			OriginalWinAmount = 60_000m,
			IsCompleted = true,
			IsPayoutSettled = false,
			CleanRoomState = CreateState(RoundPhase.Drawn, RoundState.Evaluate, ["AH", "AD", "AC", "KH", "KD"])
		};

		var machine = await adminService.GetMachineAsync(machineId, CancellationToken.None);
		Assert(
			failures,
			"Admin machine view should count recoverable unsettled rounds as active work.",
			machine.ActiveRounds == 1);

		var blocked = false;
		try
		{
			await adminService.ResetMachineAsync(adminId, machineId, CancellationToken.None);
		}
		catch (InvalidOperationException ex) when (ex.Message.Contains("active rounds", StringComparison.Ordinal))
		{
			blocked = true;
		}

		Assert(
			failures,
			"Admin reset should reject completed-but-unsettled rounds because they are still recoverable player state.",
			blocked);
	}

	private static async Task PlayerLobbyExposesWalletMachineSessionAndActiveRoundAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("22000000-0000-0000-0000-000000000001");

		SeedPlayer(store, userId, "lobby-player", 1_000_000m);
		var machine = store.Machines.Values.First(candidate => candidate.IsOpen);

		await service.CashInAsync(userId, machine.Id, 200_000m, CancellationToken.None);
		await service.DealAsync(userId, new DealRequest(machine.Id, machine.MinBet), CancellationToken.None);

		var lobby = await service.GetLobbyAsync(userId, CancellationToken.None);
		var lobbyMachine = lobby.Machines.Single(row => row.Id == machine.Id);

		Assert(
			failures,
			"Player lobby should expose the authoritative wallet balance after cash-in.",
			lobby.WalletBalance == 800_000m);
		Assert(
			failures,
			"Player lobby machine cards should include the current machine session credits.",
			lobbyMachine.Session is not null && lobbyMachine.Session.MachineCredits == 200_000m - machine.MinBet);
		Assert(
			failures,
			"Player lobby should expose recoverable active round state for resume controls.",
			lobbyMachine.ActiveRound is not null && lobbyMachine.ActiveRound.Phase == "Dealt");
	}

	private static async Task AdminDashboardAndDetailsExposeOperationalStateAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var adminService = CreateAdminService(store);
		var adminId = Guid.Parse("22000000-0000-0000-0000-000000000002");
		var userId = Guid.Parse("22000000-0000-0000-0000-000000000003");

		SeedPlayer(store, adminId, "lobby-admin", 900_000m, role: "Admin");
		SeedPlayer(store, userId, "detail-player", 700_000m);
		var machine = store.Machines.Values.First(candidate => candidate.IsOpen);
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machine.Id,
			MachineCredits = 300_000m,
			TotalCashIn = 200_000m,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;
		store.MachineLedgers[machine.Id].CapitalIn = 500_000m;
		store.MachineLedgers[machine.Id].CapitalOut = 250_000m;
		store.ActiveRounds[Guid.Parse("32000000-0000-0000-0000-000000000001")] = new GameRound
		{
			RoundId = Guid.Parse("32000000-0000-0000-0000-000000000001"),
			UserId = userId,
			MachineId = machine.Id,
			BetAmount = machine.MinBet,
			HandRank = "NoWin",
			IsCompleted = false,
			IsPayoutSettled = false,
			CleanRoomState = CreateState(RoundPhase.Dealt, RoundState.Hold, ["AS", "KD", "7C", "4H", "2S"])
		};
		store.Ledger.Add(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = 25_000m,
			BalanceAfter = 725_000m,
			Type = "AdminCredit",
			Reference = "test-credit"
		});
		var device = new CabinetDevice
		{
			MachineId = machine.Id,
			DisplayName = "Floor Cabinet Detail",
			SerialNumber = "DETAIL-CAB-001",
			SecretFingerprint = "abc123",
			CreatedByAdminId = adminId
		};
		store.CabinetDevices[device.Id] = device;

		var dashboard = await adminService.GetDashboardAsync(CancellationToken.None);
		var userDetail = await adminService.GetUserDetailAsync(userId, CancellationToken.None);
		var machineDetail = await adminService.GetMachineDetailAsync(machine.Id, CancellationToken.None);

		Assert(
			failures,
			"Admin dashboard should aggregate active sessions and recoverable rounds for control-room visibility.",
			dashboard.ActiveMachineSessions >= 1 && dashboard.RecoverableRounds >= 1 && dashboard.ObservedRtp == 0.5m);
		Assert(
			failures,
			"Admin user detail should include wallet ledger, sessions, and active rounds for the selected player.",
			userDetail.RecentLedger.Count == 1 && userDetail.Sessions.Count == 1 && userDetail.ActiveRounds.Count == 1);
		Assert(
			failures,
			"Reconciliation should surface missing machine history and exclude unrelated wallet entries.",
			userDetail.MachineCreditReconciliation.ExpectedCredits == 0m
			&& userDetail.MachineCreditReconciliation.AvailableCredits == 300_000m
			&& userDetail.MachineCreditReconciliation.Difference == 300_000m);
		Assert(
			failures,
			"Admin machine detail should include ledger totals, active rounds, and cabinet devices.",
			machineDetail.CapitalIn == 500_000m
			&& machineDetail.CapitalOut == 250_000m
			&& machineDetail.ActiveRounds.Count == 1
			&& machineDetail.CabinetDevices.Count == 1);

		(string Type, decimal Amount)[] history =
		[
			("MachineCashIn", -350_000m), ("MachineCashOut", 51_000m),
			("Bet", -5_000m), ("DrawBet", -1_500m), ("TakeHalf", 2_500m), ("Cashout", 5_000m)
		];
		foreach (var entry in history)
			store.Ledger.Add(new WalletLedgerEntry { UserId = userId, Type = entry.Type, Amount = entry.Amount });

		session.MachineCredits -= 100m;
		session.ReservedStake = 100m;
		var pending = store.ActiveRounds.Values.Single(round => round.UserId == userId);
		pending.IsCompleted = true;
		pending.WinAmount = 12_500m;
		pending.SettledAmount = 2_500m;
		var reconciled = (await adminService.GetUserDetailAsync(userId, CancellationToken.None)).MachineCreditReconciliation;
		Assert(
			failures,
			"Machine credit reconciliation should include partial antes and settled awards, and distinguish reserved credits from pending awards.",
			reconciled.DealWagers == 5_000m && reconciled.DrawAntes == 1_500m && reconciled.SettledAwards == 7_500m
			&& reconciled.AvailableCredits == 299_900m && reconciled.ReservedStake == 100m && reconciled.PendingAwards == 10_000m
			&& reconciled.ExpectedCredits == 300_000m && reconciled.Difference == 0m);
	}

	private static async Task AdminResetAllowsClosedSessionsWithoutActiveRoundsAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var adminService = CreateAdminService(store);
		var adminId = Guid.Parse("20000000-0000-0000-0000-000000000012");
		var userId = Guid.Parse("20000000-0000-0000-0000-000000000013");

		SeedPlayer(store, adminId, "reset-admin", 500_000m, role: "Admin");
		SeedPlayer(store, userId, "reset-credits", 2_000_000m);

		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 40_000_000m,
			TotalCashIn = 1_000_000m,
			IsMachineClosed = true,
			CounterplayScore = 4,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;
		store.MachineLedgers[machineId].CapitalIn = 900_000m;
		store.MachineLedgers[machineId].CapitalOut = 700_000m;

		var threw = false;
		try
		{
			await adminService.ResetMachineAsync(adminId, machineId, CancellationToken.None);
		}
		catch
		{
			threw = true;
		}

		Assert(
			failures,
			"Admin reset should not block solely because a closed machine session still has credits when no recoverable round exists.",
			!threw);
		Assert(
			failures,
			"Admin reset should clear closed-session credits, total cash-in, close state, and counterplay score.",
			session.MachineCredits == 0m && session.TotalCashIn == 0m && !session.IsMachineClosed && session.CounterplayScore == 0);
		Assert(
			failures,
			"Admin reset should still zero the machine ledger state.",
			store.MachineLedgers[machineId].CapitalIn == 0m && store.MachineLedgers[machineId].CapitalOut == 0m);
	}

	private static async Task CabinetSnapshotExposesComputedAutoHoldAdviceAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("21000000-0000-0000-0000-000000000020");

		SeedPlayer(store, userId, "cabinet-advice", 1_000_000m);

		var machine = store.Machines.Values.First(candidate => candidate.IsOpen);
		await service.CashInAsync(userId, machine.Id, 200_000m, CancellationToken.None);

		var deal = await service.DealAsync(userId, new DealRequest(machine.Id, machine.MinBet), CancellationToken.None);
		var snapshot = await service.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);
		var expected = FiveCardDrawEngine.ComputeAdvisedHolds(deal.Cards.Select(card =>
		{
			Assert(failures, "Dealt cards should expose canonical card codes.", !string.IsNullOrWhiteSpace(card.Code));
			return CleanRoomCard.FromCode(card.Code!);
		}).ToArray());

		Assert(
			failures,
			"Cabinet snapshots in hold state should expose computed auto-hold advice, not the current held-index list.",
			snapshot.GameState == "hold"
			&& snapshot.Hand.AdvisedHolds is not null
			&& snapshot.Hand.HeldIndexes.Count == 0
			&& snapshot.Hand.AdvisedHolds.SequenceEqual(expected));
	}

	private static async Task DoubleUpCardsExposeCanonicalShortSuitCardIdsAsync(List<string> failures)
	{
		var store = new InMemoryDataStore();
		var service = CreateService(store);
		var userId = Guid.Parse("21000000-0000-0000-0000-000000000021");

		SeedPlayer(store, userId, "du-short-suit-card-id", 1_000_000m);
		var machineId = store.Machines.Values.First(machine => machine.IsOpen).Id;
		var session = new MachineSessionState
		{
			UserId = userId,
			MachineId = machineId,
			MachineCredits = 200_000m,
			TotalCashIn = 200_000m,
			LastUpdatedUtc = DateTime.UtcNow
		};
		store.MachineSessions[session.SessionId] = session;

		var round = new GameRound
		{
			UserId = userId,
			MachineId = machineId,
			BetAmount = 5_000m,
			InitialCards = FiveCardDrawEngine.ParseCards(["AS", "AD", "8C", "8H", "2S"]).Select(c => c.ToLegacyPokerCard()).ToList(),
			FinalCards = FiveCardDrawEngine.ParseCards(["AS", "AD", "8C", "8H", "2S"]).Select(c => c.ToLegacyPokerCard()).ToList(),
			HandRank = "TwoPair",
			WinAmount = 10_000m,
			OriginalWinAmount = 10_000m,
			IsCompleted = true,
			CleanRoomState = CreateState(RoundPhase.Drawn, RoundState.Evaluate, ["AS", "AD", "8C", "8H", "2S"]),
			DoubleUpOffered = true
		};
		store.ActiveRounds[round.RoundId] = round;

		var started = await service.StartDoubleUpAsync(userId, round.RoundId, CancellationToken.None);
		var activeRound = await service.GetActiveRoundAsync(userId, machineId, CancellationToken.None);
		var cards = new[] { started.DealerCard }
			.Concat(started.CardTrail ?? [])
			.Concat(activeRound?.DoubleUpSession?.CardTrail ?? [])
			.Where(card => card is not null)
			.Cast<PokerCardDto>()
			.ToArray();

		Assert(failures, "Double-up regression setup should expose at least one card DTO.", cards.Length > 0);
		foreach (var card in cards)
		{
			var expected = ExpectedShortSuitCardId(card.Rank, card.Suit);
			Assert(
				failures,
				$"Double-up card {card.Code ?? card.Rank + card.Suit} should expose canonical CardId {expected}, not {card.CardId}; otherwise legacy render paths can show a stale/fallback 10 after machine close.",
				card.CardId == expected);
		}
	}

	private static int ExpectedShortSuitCardId(string rank, string suit)
	{
		var rankIndex = rank switch
		{
			"2" => 0,
			"3" => 1,
			"4" => 2,
			"5" => 3,
			"6" => 4,
			"7" => 5,
			"8" => 6,
			"9" => 7,
			"10" => 8,
			"J" => 9,
			"Q" => 10,
			"K" => 11,
			"A" => 12,
			_ => 0
		};
		var suitOffset = suit switch
		{
			"H" => 0,
			"D" => 13,
			"C" => 26,
			"S" => 39,
			_ => 0
		};
		return suitOffset + rankIndex + 1;
	}

	private static MachineSessionState GetSession(InMemoryDataStore store, Guid userId, int machineId)
		=> store.MachineSessions.Values.First(session => session.UserId == userId && session.MachineId == machineId);

	private static GameService CreateService(InMemoryDataStore store, IEntropyGenerator? entropy = null, IMachineStateCache? cache = null)
		=> new(new InMemoryDataStoreAdapter(store), entropy ?? new DefaultEntropyGenerator(), cache ?? new NullMachineStateCache(), new SpectatorTracker());

	private class RoundReadGateDataStore : DispatchProxy
	{
		private readonly TaskCompletionSource<bool> firstRoundRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource<bool> secondRoundRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private readonly TaskCompletionSource<bool> releaseFirstRoundRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private IDataStore? inner;
		private int roundReadCount;

		public Task FirstRoundRead => firstRoundRead.Task;
		public Task SecondRoundRead => secondRoundRead.Task;

		public static (IDataStore Store, RoundReadGateDataStore Gate) Create(IDataStore inner)
		{
			var store = DispatchProxy.Create<IDataStore, RoundReadGateDataStore>();
			var gate = (RoundReadGateDataStore)(object)store;
			gate.inner = inner;
			return (store, gate);
		}

		public void ReleaseFirstRoundRead()
			=> releaseFirstRoundRead.TrySetResult(true);

		protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
		{
			if (targetMethod?.Name == nameof(IDataStore.GetRoundAsync))
			{
				if (Interlocked.Increment(ref roundReadCount) == 1)
				{
					firstRoundRead.TrySetResult(true);
					return GetRoundAfterReleaseAsync((Guid)args![0]!);
				}

				secondRoundRead.TrySetResult(true);
			}

			return targetMethod!.Invoke(inner, args);
		}

		private async Task<GameRound?> GetRoundAfterReleaseAsync(Guid roundId)
		{
			await releaseFirstRoundRead.Task;
			return await inner!.GetRoundAsync(roundId);
		}
	}

	private static AdminService CreateAdminService(InMemoryDataStore store)
		=> new(
			store,
			Mock.Of<Lucky5.Infrastructure.Persistence.IPersistentStateStore>(),
			Mock.Of<Lucky5.Infrastructure.Persistence.IPersistentStateCoordinator>());

	private static FiveCardDrawState CreateState(RoundPhase phase, RoundState state, IReadOnlyList<string> cards, bool[]? held = null)
	{
		var hand = cards.Select(CleanRoomCard.FromCode).ToArray();
		return new FiveCardDrawState(
			SeedToken: 0UL,
			Deck: hand,
			Hand: hand,
			DrawIndex: hand.Length,
			Held: held ?? [false, false, false, false, false],
			Phase: phase,
			State: state);
	}

	private sealed class SignalingEntropyGenerator(ulong fixedSeed, ManualResetEventSlim seedRequested) : IEntropyGenerator
	{
		public ulong CreateSeed(Guid userId, int machineId, decimal betAmount, MachineLedgerState ledger)
		{
			seedRequested.Set();
			return fixedSeed;
		}
	}

	private sealed class FixedEntropyGenerator(ulong fixedSeed) : IEntropyGenerator
	{
		public ulong CreateSeed(Guid userId, int machineId, decimal betAmount, MachineLedgerState ledger)
			=> fixedSeed;
	}

	private sealed class NullMachineStateCache : IMachineStateCache
	{
		public Task<ActiveRoundStateDto?> GetActiveRoundAsync(Guid userId, int machineId) => Task.FromResult<ActiveRoundStateDto?>(null);

		public void SetActiveRound(Guid userId, int machineId, ActiveRoundStateDto? dto)
		{
		}

		public void InvalidateActiveRound(Guid userId, int machineId)
		{
		}

		public Task<MachineSessionDto?> GetMachineSessionAsync(Guid userId, int machineId) => Task.FromResult<MachineSessionDto?>(null);

		public void SetMachineSession(Guid userId, int machineId, MachineSessionDto dto)
		{
		}

		public void InvalidateMachineSession(Guid userId, int machineId)
		{
		}
	}

	private static void SeedPlayer(InMemoryDataStore store, Guid userId, string username, decimal walletBalance, string role = "Player")
	{
		var user = new User
		{
			Id = userId,
			Username = username,
			PhoneNumber = $"+961{Math.Abs(username.GetHashCode()):0000000}",
			PasswordHash = "test-hash",
			IsOtpVerified = true,
			Role = role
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
			LastSeenUtc = DateTime.UtcNow
		};
	}

	private static void Assert(List<string> failures, string message, bool condition)
	{
		if (!condition)
		{
			failures.Add(message);
		}
	}
}
