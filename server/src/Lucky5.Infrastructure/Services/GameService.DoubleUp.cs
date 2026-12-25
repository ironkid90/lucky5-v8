namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;

public sealed partial class GameService
{
	public async Task<DoubleUpResultDto> StartDoubleUpAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		// Round lock FIRST: concurrent starts for the same round must block before
		// reading the round (regression-tested serialization contract). The session
		// gate is taken inside — lock order is always round lock → session gate.
		var startLock = await AcquireDoubleUpStartLockAsync(roundId, cancellationToken);

		try
		{
			var probe = await store.GetRoundAsync(roundId);
			if (probe == null || probe.UserId != userId)
				throw new KeyNotFoundException("Round not found");
			return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
				() => StartDoubleUpCoreAsync(userId, roundId, cancellationToken));
		}
		finally
		{
			startLock.Gate.Release();
			ReleaseDoubleUpStartLockReference(roundId, startLock);
		}
	}

	private static async Task<DoubleUpStartLock> AcquireDoubleUpStartLockAsync(Guid roundId, CancellationToken cancellationToken)
	{
		while (true)
		{
			var startLock = DoubleUpStartLocks.GetOrAdd(roundId, _ => new DoubleUpStartLock());
			if (!TryRetainDoubleUpStartLock(roundId, startLock))
			{
				continue;
			}

			try
			{
				await startLock.Gate.WaitAsync(cancellationToken);
				return startLock;
			}
			catch
			{
				ReleaseDoubleUpStartLockReference(roundId, startLock);
				throw;
			}
		}
	}

	private static bool TryRetainDoubleUpStartLock(Guid roundId, DoubleUpStartLock startLock)
	{
		lock (startLock.SyncRoot)
		{
			if (!DoubleUpStartLocks.TryGetValue(roundId, out var currentLock)
				|| !ReferenceEquals(currentLock, startLock))
			{
				return false;
			}

			startLock.ReferenceCount++;
			return true;
		}
	}

	private static void ReleaseDoubleUpStartLockReference(Guid roundId, DoubleUpStartLock startLock)
	{
		var disposeLock = false;
		lock (startLock.SyncRoot)
		{
			startLock.ReferenceCount--;
			if (startLock.ReferenceCount == 0)
			{
				DoubleUpStartLocks.TryRemove(roundId, out _);
				disposeLock = true;
			}
		}

		if (disposeLock)
		{
			startLock.Gate.Dispose();
		}
	}

	private async Task<DoubleUpResultDto> StartDoubleUpCoreAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.IsPayoutSettled)
			throw new InvalidOperationException("Payout already settled");
		if (!round.IsCompleted || round.OutstandingAward <= 0)
			throw new InvalidOperationException("No win to double up");
		round.DoubleUpOffered = true;

		if (round.DoubleUpSession is { IsTerminal: false } existingSession)
		{
			var existingSessionBank = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
			var existingNoise = GenerateNoise(round.RoundEntropySeed, existingSession.CurrentRoundIndex);
			var existingLuckyMult = existingSession.IsNoLoseActive
				? existingSession.LuckyHitCount <= 1
					? existingSession.Options.FirstLuckyMultiplier
					: existingSession.Options.RepeatLuckyMultiplier
				: 1;
			var existingCursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
			return new DoubleUpResultDto(roundId, "Started", existingSession.CurrentAmount, existingSessionBank.MachineCredits,
				DealerCard: ToCleanRoomDto(existingSession.DealerCard),
				SwitchesRemaining: existingSession.Options.MaxSwitchesPerRound - existingSession.SwitchCountInRound,
				IsNoLoseActive: existingSession.IsNoLoseActive,
				LuckyMultiplier: existingLuckyMult,
				CurrentRoundIndex: existingSession.CurrentRoundIndex,
				Noise: existingNoise,
				CardTrail: BuildCardTrail(existingSession),
				BoardHandRank: existingSession.BoardHandRank?.ToString(),
				BoardBonusAmount: existingSession.LastBoardBonusAmount,
				SlotIndex: existingSession.LastResolvedBoardSlotIndex,
				IsLucky5Active: existingSession.IsNoLoseActive,
				CurrentBonusAmount: existingSession.BoardBonusTotal,
				AceCard: round.AceCard != null,
				AceMultiplier: round.AceMultiplier,
				AceMultiplierFired: round.AceMultiplierFired,
				StateVersion: existingCursor.StateVersion,
				SequenceNumber: existingCursor.SequenceNumber);
		}

		var machine = await RequireMachineAsync(round.MachineId);
		var sessionBank = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		if (sessionBank.IsMachineClosed || sessionBank.MachineCredits >= (round.CloseThresholdAtDeal ?? machine.CloseThreshold))
			throw new InvalidOperationException("Machine closed - take score and cash out to wallet");
		var machineCreditBaseline = (int)Math.Min(sessionBank.MachineCredits, int.MaxValue);

		// WinAmount already includes the Ace multiplier from DrawAsync.
		var startingAmount = (int)round.OutstandingAward;
		var engine = CabinetVariantFactory.GetEngine(round.VariantAtDeal ?? machine.GameId);

		Lucky5DoubleUpSession session;
		if ((round.VariantAtDeal ?? machine.GameId) == 1)
		{
			var ledger = await RequireMachineLedgerAsync(round.MachineId);
			var policyState = BuildMachinePolicyState(ledger);
			var playDeck = MachinePolicy.BuildDoubleUpPlayDeck(
				FiveCardDrawEngine.BuildStandardDeck(),
				round.RoundEntropySeed,
				ledger.RoundsSinceLucky5Hit,
				ledger.NetSinceLastClose,
				round.PolicyMode,
				policyState,
				startingAmount,
				machineCreditBaseline);
			var steering = MachinePolicy.BuildDoubleUpSteeringProfile(
				round.RoundEntropySeed,
				ledger.RoundsSinceLucky5Hit,
				ledger.NetSinceLastClose,
				round.PolicyMode,
				policyState,
				startingAmount,
				machineCreditBaseline);

			var specialRules = EngineCfg.ResolvedSpecialRules;
			session = Lucky5DoubleUpEngine.CreateSessionFromDeck(
				round.RoundEntropySeed,
				playDeck,
				startingAmount,
				machineCreditBaseline,
				new Lucky5DoubleUpOptions(
					FirstLuckyMultiplier: specialRules.LuckyFiveFirstSwitchMultiplier,
					RepeatLuckyMultiplier: specialRules.LuckyFiveRepeatSwitchMultiplier,
					MaxCreditLimit: Decimal.ToInt32(round.CloseThresholdAtDeal ?? machine.CloseThreshold),
					AceCountsHiOrLo: specialRules.AceAutoWinsDoubleUp,
					LuckyFiveArmsNoLose: specialRules.LuckyFiveSwitchArmsNoLose),
				Decimal.ToInt32(round.BetAmount),
				steering: steering);
		}
		else
		{
			session = (Lucky5DoubleUpSession)engine.StartDoubleUp(startingAmount, round.RoundEntropySeed, machineCreditBaseline, Decimal.ToInt32(round.BetAmount));
		}

		round.DoubleUpSession = session;
		round.EnteredDoubleUp = true;

		await store.SaveRoundAsync(round);
		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);

		var noise = GenerateNoise(round.RoundEntropySeed, 0);
		InvalidateCaches(userId, round.MachineId);
		return new DoubleUpResultDto(roundId, "Started", session.CurrentAmount, sessionBank.MachineCredits,
			DealerCard: ToCleanRoomDto(session.DealerCard),
			SwitchesRemaining: session.Options.MaxSwitchesPerRound - session.SwitchCountInRound,
			IsNoLoseActive: session.IsNoLoseActive,
			LuckyMultiplier: 1,
			CurrentRoundIndex: session.CurrentRoundIndex,
			Noise: noise,
			CardTrail: BuildCardTrail(session),
			BoardHandRank: session.BoardHandRank?.ToString(),
			BoardBonusAmount: session.LastBoardBonusAmount,
			SlotIndex: session.LastResolvedBoardSlotIndex,
			IsLucky5Active: session.IsNoLoseActive,
			CurrentBonusAmount: session.BoardBonusTotal,
			AceCard: round.AceCard != null,
			AceMultiplier: round.AceMultiplier,
			AceMultiplierFired: round.AceMultiplierFired,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
	}

	public async Task<DoubleUpResultDto> SwitchDealerAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		var probe = await store.GetRoundAsync(roundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => SwitchDealerCoreAsync(userId, roundId, cancellationToken));
	}

	private async Task<DoubleUpResultDto> SwitchDealerCoreAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.DoubleUpSession is null)
			throw new InvalidOperationException("Double-up session not started");

		var session = Lucky5DoubleUpEngine.SwitchDealer(round.DoubleUpSession);
		round.DoubleUpSession = session;
		var isLucky = session.DealerCard.Rank == 5 && session.DealerCard.Suit == 'S';
		var luckyMult = 0;

		var ledger = await RequireMachineLedgerAsync(round.MachineId);

		if (isLucky)
		{
			luckyMult = session.LuckyHitCount == 1 ? session.Options.FirstLuckyMultiplier : session.Options.RepeatLuckyMultiplier;
			ledger.RoundsSinceLucky5Hit = 0;
			await store.UpdateMachineLedgerAsync(ledger);
		}

		await store.SaveRoundAsync(round);

		var sessionBank = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		var noise = GenerateNoise(round.RoundEntropySeed, session.CurrentRoundIndex);

		if (session.IsTerminal && session.TerminalOutcome == Lucky5DoubleUpOutcome.MachineClosed)
		{
			await FinalizeDoubleUpAsync(round, sessionBank, session.CashoutCredits);
			var closedCursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
			InvalidateCaches(userId, round.MachineId);
			return new DoubleUpResultDto(roundId, "MachineClosed", session.CashoutCredits, sessionBank.MachineCredits,
				DealerCard: ToCleanRoomDto(session.DealerCard),
				SwitchesRemaining: 0,
				IsNoLoseActive: session.IsNoLoseActive,
				LuckyMultiplier: luckyMult,
				CurrentRoundIndex: session.CurrentRoundIndex,
				Noise: noise,
				CardTrail: BuildCardTrail(session),
				BoardHandRank: session.BoardHandRank?.ToString(),
				BoardBonusAmount: session.LastBoardBonusAmount,
				SlotIndex: session.LastResolvedBoardSlotIndex,
				IsLucky5Active: session.IsNoLoseActive,
				CurrentBonusAmount: session.BoardBonusTotal,
				StateVersion: closedCursor.StateVersion,
				SequenceNumber: closedCursor.SequenceNumber);
		}

		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
		InvalidateCaches(userId, round.MachineId);
		return new DoubleUpResultDto(roundId, isLucky ? "Lucky5" : "Switched", session.CurrentAmount, sessionBank.MachineCredits,
			DealerCard: ToCleanRoomDto(session.DealerCard),
			SwitchesRemaining: session.Options.MaxSwitchesPerRound - session.SwitchCountInRound,
			IsNoLoseActive: session.IsNoLoseActive,
			LuckyMultiplier: luckyMult,
			CurrentRoundIndex: session.CurrentRoundIndex,
			Noise: noise,
			CardTrail: BuildCardTrail(session),
			BoardHandRank: session.BoardHandRank?.ToString(),
			BoardBonusAmount: session.LastBoardBonusAmount,
			SlotIndex: session.LastResolvedBoardSlotIndex,
			IsLucky5Active: session.IsNoLoseActive,
			CurrentBonusAmount: session.BoardBonusTotal,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
	}

	public async Task<DoubleUpResultDto> SwapDoubleUpCardAsync(Guid userId, Guid roundId, int swapPosition, CancellationToken cancellationToken)
	{
		var probe = await store.GetRoundAsync(roundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => SwapDoubleUpCardCoreAsync(userId, roundId, swapPosition, cancellationToken));
	}

	private async Task<DoubleUpResultDto> SwapDoubleUpCardCoreAsync(Guid userId, Guid roundId, int swapPosition, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.DoubleUpSession is null)
			throw new InvalidOperationException("Double-up session not started");

		var session = Lucky5DoubleUpEngine.SwapChallenger(round.DoubleUpSession, swapPosition);
		round.DoubleUpSession = session;
		await store.SaveRoundAsync(round);
		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);

		var sessionBank = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		var noise = GenerateNoise(round.RoundEntropySeed, session.CurrentRoundIndex);

		return new DoubleUpResultDto(
			roundId,
			"SwapCard",
			session.CurrentAmount,
			sessionBank.MachineCredits,
			DealerCard: ToCleanRoomDto(session.DealerCard),
			ChallengerCard: ToCleanRoomDto(session.Deck[swapPosition]),
			SwitchesRemaining: session.Options.MaxSwitchesPerRound - session.SwitchCountInRound,
			IsNoLoseActive: session.IsNoLoseActive,
			CurrentRoundIndex: session.CurrentRoundIndex,
			Noise: noise,
			CardTrail: BuildCardTrail(session),
			BoardHandRank: session.BoardHandRank?.ToString(),
			BoardBonusAmount: session.LastBoardBonusAmount,
			SlotIndex: session.LastResolvedBoardSlotIndex,
			IsLucky5Active: session.IsNoLoseActive,
			CurrentBonusAmount: session.BoardBonusTotal,
			SwapActivePosition: session.SwapActivePosition,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
	}

	public async Task<DoubleUpResultDto> GuessDoubleUpAsync(Guid userId, Guid roundId, string guess, CancellationToken cancellationToken)
	{
		var probe = await store.GetRoundAsync(roundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => GuessDoubleUpCoreAsync(userId, roundId, guess, cancellationToken));
	}

	private async Task<DoubleUpResultDto> GuessDoubleUpCoreAsync(Guid userId, Guid roundId, string guess, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.IsPayoutSettled)
			throw new InvalidOperationException("Payout already settled");
		if (round.DoubleUpSession is null)
			throw new InvalidOperationException("Double-up session not started. Call StartDoubleUp first.");

		var normalizedGuess = guess?.Trim() ?? string.Empty;
        var parsedGuess = normalizedGuess.ToLowerInvariant() switch
        {
            "big" => BigSmallGuess.Big,
            "small" => BigSmallGuess.Small,
            _ => throw new InvalidOperationException("Guess must be Big or Small")
        };
		var previousRoundIndex = round.DoubleUpSession.CurrentRoundIndex;
		var resolution = Lucky5DoubleUpEngine.ResolveGuess(round.DoubleUpSession, parsedGuess);
		round.DoubleUpSession = resolution.Session;
		var sessionBank = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		var noise = GenerateNoise(round.RoundEntropySeed, resolution.Session.CurrentRoundIndex);

		DoubleUpResultDto guessResult;
		CabinetStateCursor cursor;
		switch (resolution.Outcome)
		{
			case Lucky5DoubleUpOutcome.Win:
				if (!resolution.Session.IsTerminal && resolution.Session.CurrentRoundIndex > previousRoundIndex)
				{
					round.LastTakeHalfStep ??= round.TakeHalfUsed ? previousRoundIndex : -1;
					round.TakeHalfUsed = true;
				}
				await store.SaveRoundAsync(round);
				cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
				var winLuckyMult = resolution.Session.IsNoLoseActive
					? resolution.Session.LuckyHitCount <= 1
						? resolution.Session.Options.FirstLuckyMultiplier
						: resolution.Session.Options.RepeatLuckyMultiplier
					: 1;
				guessResult = new DoubleUpResultDto(
					roundId,
					"Win",
					resolution.NextAmount,
					sessionBank.MachineCredits,
					DealerCard: ToCleanRoomDto(resolution.Session.DealerCard),
					ChallengerCard: ToCleanRoomDto(resolution.ChallengerCard),
					SwitchesRemaining: resolution.Session.Options.MaxSwitchesPerRound - resolution.Session.SwitchCountInRound,
					IsNoLoseActive: resolution.Session.IsNoLoseActive,
					LuckyMultiplier: winLuckyMult,
					CurrentRoundIndex: resolution.Session.CurrentRoundIndex,
					Noise: noise,
					CardTrail: BuildCardTrail(resolution.Session),
					BoardHandRank: resolution.Session.BoardHandRank?.ToString(),
					BoardBonusAmount: resolution.Session.LastBoardBonusAmount,
					SlotIndex: resolution.Session.LastResolvedBoardSlotIndex,
					IsLucky5Active: resolution.Session.IsNoLoseActive,
					CurrentBonusAmount: resolution.Session.BoardBonusTotal,
					StateVersion: cursor.StateVersion,
					SequenceNumber: cursor.SequenceNumber);
				break;

			case Lucky5DoubleUpOutcome.SafeFail:
				await FinalizeDoubleUpAsync(round, sessionBank, resolution.CashoutCredits);
				cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
				guessResult = new DoubleUpResultDto(
					roundId,
					"SafeFail",
					resolution.CashoutCredits,
					sessionBank.MachineCredits,
					DealerCard: ToCleanRoomDto(resolution.DealerCard),
					ChallengerCard: ToCleanRoomDto(resolution.ChallengerCard),
					SwitchesRemaining: 0,
					IsNoLoseActive: false,
					CurrentRoundIndex: resolution.Session.CurrentRoundIndex,
					Noise: noise,
					CardTrail: BuildCardTrail(resolution.Session),
					BoardHandRank: resolution.Session.BoardHandRank?.ToString(),
					BoardBonusAmount: resolution.Session.LastBoardBonusAmount,
					SlotIndex: resolution.Session.LastResolvedBoardSlotIndex,
					IsLucky5Active: false,
					CurrentBonusAmount: resolution.Session.BoardBonusTotal,
					StateVersion: cursor.StateVersion,
					SequenceNumber: cursor.SequenceNumber);
				break;

			case Lucky5DoubleUpOutcome.MachineClosed:
				await FinalizeDoubleUpAsync(round, sessionBank, resolution.CashoutCredits);
				cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
				guessResult = new DoubleUpResultDto(
					roundId,
					"MachineClosed",
					resolution.CashoutCredits,
					sessionBank.MachineCredits,
					DealerCard: ToCleanRoomDto(resolution.DealerCard),
					ChallengerCard: ToCleanRoomDto(resolution.ChallengerCard),
					SwitchesRemaining: 0,
					IsNoLoseActive: resolution.Session.IsNoLoseActive,
					CurrentRoundIndex: resolution.Session.CurrentRoundIndex,
					Noise: noise,
					CardTrail: BuildCardTrail(resolution.Session),
					BoardHandRank: resolution.Session.BoardHandRank?.ToString(),
					BoardBonusAmount: resolution.Session.LastBoardBonusAmount,
					SlotIndex: resolution.Session.LastResolvedBoardSlotIndex,
					IsLucky5Active: resolution.Session.IsNoLoseActive,
					CurrentBonusAmount: resolution.Session.BoardBonusTotal,
					StateVersion: cursor.StateVersion,
					SequenceNumber: cursor.SequenceNumber);
				break;

			default:
				await FinalizeDoubleUpAsync(round, sessionBank, 0);
				round.WinAmount = 0;
				await store.SaveRoundAsync(round);
				cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
				guessResult = new DoubleUpResultDto(
					roundId,
					"Lose",
					0,
					sessionBank.MachineCredits,
					DealerCard: ToCleanRoomDto(resolution.DealerCard),
					ChallengerCard: ToCleanRoomDto(resolution.ChallengerCard),
					SwitchesRemaining: 0,
					CurrentRoundIndex: resolution.Session.CurrentRoundIndex,
					Noise: noise,
					CardTrail: BuildCardTrail(resolution.Session),
					BoardHandRank: resolution.Session.BoardHandRank?.ToString(),
					BoardBonusAmount: resolution.Session.LastBoardBonusAmount,
					SlotIndex: resolution.Session.LastResolvedBoardSlotIndex,
					IsLucky5Active: false,
					CurrentBonusAmount: resolution.Session.BoardBonusTotal,
					StateVersion: cursor.StateVersion,
					SequenceNumber: cursor.SequenceNumber);
				break;
		}
		InvalidateCaches(userId, round.MachineId);
		return guessResult;
	}

	public async Task<DoubleUpResultDto> CashoutDoubleUpAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		var probe = await store.GetRoundAsync(roundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => CashoutDoubleUpCoreAsync(userId, roundId, cancellationToken));
	}

	private async Task<DoubleUpResultDto> CashoutDoubleUpCoreAsync(Guid userId, Guid roundId, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		var session = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		var cashoutAmount = (int)round.OutstandingAward;
		if (round.IsPayoutSettled)
		{
			var earlyStatus = session.IsMachineClosed ? "MachineClosed" : "Cashout";
			var earlyCursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
			return new DoubleUpResultDto(roundId, earlyStatus, 0, session.MachineCredits,
				StateVersion: earlyCursor.StateVersion,
				SequenceNumber: earlyCursor.SequenceNumber);
		}

		CabinetStateCursor cursor;
		if (round.DoubleUpSession != null && !round.DoubleUpSession.IsTerminal)
		{
			await FinalizeDoubleUpAsync(round, session, cashoutAmount);
			cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
		}
		else if (round.DoubleUpSession == null)
		{
			session.MachineCredits += cashoutAmount;
			session.LastUpdatedUtc = DateTime.UtcNow;
			round.SettledAmount += cashoutAmount;
			round.IsPayoutSettled = true;

			var ledger = await RequireMachineLedgerAsync(round.MachineId);
			var delta = round.SettledAmount - round.OriginalWinAmount;
			if (delta != 0) ledger.CapitalOut += delta;
			ledger.LastWinChannel = round.JackpotWinAmount > 0 ? WinChannel.Jackpot : WinChannel.BaseGame;
			ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);

			await store.UpdateMachineLedgerAsync(ledger);

			var machine = await RequireMachineAsync(round.MachineId);
			session.IsMachineClosed = session.MachineCredits >= (round.CloseThresholdAtDeal ?? machine.CloseThreshold);
			await store.UpdateMachineSessionAsync(session);

			var profile = await RequireProfileAsync(userId);
			await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
			{
				UserId = userId,
				Amount = cashoutAmount,
				BalanceAfter = session.MachineCredits, // represents machine context here
				TransactionType = "Cashout",
				ReferenceId = round.RoundId.ToString("N"),
				CreatedUtc = DateTime.UtcNow
			});

			await store.SaveRoundAsync(round);
			cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
		}
		else
		{
			cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);
		}
		var status = session.IsMachineClosed ? "MachineClosed" : "Cashout";
		InvalidateCaches(userId, round.MachineId);
		return new DoubleUpResultDto(roundId, status, cashoutAmount, session.MachineCredits,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
	}

	public async Task<DoubleUpResultDto> TakeHalfAsync(Guid userId, Guid roundId, CancellationToken cancellationToken, int expectedRoundIndex = 0)
	{
		var probe = await store.GetRoundAsync(roundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => TakeHalfCoreAsync(userId, roundId, expectedRoundIndex));
	}

	private async Task<DoubleUpResultDto> TakeHalfCoreAsync(Guid userId, Guid roundId, int expectedRoundIndex)
	{
		var round = await store.GetRoundAsync(roundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.IsPayoutSettled || round.DoubleUpSession is { IsTerminal: true })
			throw new InvalidOperationException("Payout already settled");
		var roundIndex = round.DoubleUpSession?.CurrentRoundIndex ?? 0;
		if (expectedRoundIndex != roundIndex)
			throw new InvalidOperationException("Double-up step changed. Restore the cabinet before taking half.");
		if (round.TakeHalfUsedOnCurrentStep)
			throw new InvalidOperationException("Take-half already used this step");

		var machine = await RequireMachineAsync(round.MachineId);
		var session = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		var currentAmount = (int)round.OutstandingAward;
		if (currentAmount <= 1) throw new InvalidOperationException("Amount too small to split");

		var half = currentAmount / 2;
		var remaining = currentAmount - half;

		// Add half to machine credits immediately
		session.MachineCredits += half;
		session.LastUpdatedUtc = DateTime.UtcNow;
		session.IsMachineClosed = session.MachineCredits >= (round.CloseThresholdAtDeal ?? machine.CloseThreshold);

		// Update round state
		round.TakeHalfUsed = true;
		round.LastTakeHalfStep = roundIndex;
		round.SettledAmount += half;

        await store.UpdateMachineSessionAsync(session);

		// Record ledger entry
		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = half,
			BalanceAfter = session.MachineCredits, // context of machine credits
			TransactionType = "TakeHalf",
			ReferenceId = round.RoundId.ToString("N"),
			CreatedUtc = DateTime.UtcNow
		});

		// Update double-up session if active
		if (round.DoubleUpSession != null)
		{
			round.DoubleUpSession = round.DoubleUpSession with { CurrentAmount = remaining };
		}

		await store.SaveRoundAsync(round);
		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);

		var noise = GenerateNoise(round.RoundEntropySeed, 0);
		var switchesRemaining = round.DoubleUpSession is null
			? 0
			: round.DoubleUpSession.Options.MaxSwitchesPerRound - round.DoubleUpSession.SwitchCountInRound;
		InvalidateCaches(userId, round.MachineId);
		return new DoubleUpResultDto(roundId, "TookHalf", remaining, session.MachineCredits,
			DealerCard: round.DoubleUpSession != null ? ToCleanRoomDto(round.DoubleUpSession.DealerCard) : null,
			SwitchesRemaining: switchesRemaining,
			IsNoLoseActive: round.DoubleUpSession?.IsNoLoseActive ?? false,
			CurrentRoundIndex: roundIndex,
			Noise: noise,
			CardTrail: round.DoubleUpSession is null ? null : BuildCardTrail(round.DoubleUpSession),
			BoardHandRank: round.DoubleUpSession?.BoardHandRank?.ToString(),
			BoardBonusAmount: round.DoubleUpSession?.LastBoardBonusAmount ?? 0,
			SlotIndex: round.DoubleUpSession?.LastResolvedBoardSlotIndex ?? 0,
			CurrentBonusAmount: round.DoubleUpSession?.BoardBonusTotal,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
	}

	private async Task FinalizeDoubleUpAsync(GameRound round, MachineSessionState session, int cashoutCredits)
	{
		if (round.IsPayoutSettled)
		{
			return;
		}

		var machine = await RequireMachineAsync(round.MachineId);
		session.MachineCredits += cashoutCredits;
		session.LastUpdatedUtc = DateTime.UtcNow;
		session.IsMachineClosed = session.MachineCredits >= (round.CloseThresholdAtDeal ?? machine.CloseThreshold);
		round.IsPayoutSettled = true;
		round.SettledAmount += cashoutCredits;
		var ledgerDelta = round.SettledAmount - round.OriginalWinAmount;

		var ledger = await RequireMachineLedgerAsync(round.MachineId);
		if (ledgerDelta != 0)
		{
			ledger.CapitalOut += ledgerDelta;
			ledger.DoubleUpCapitalOut += ledgerDelta;
		}
		if (cashoutCredits <= 0)
		{
			ledger.LastWinChannel = WinChannel.None;
		}
		else if (cashoutCredits > round.OriginalWinAmount)
		{
			ledger.LastWinChannel = WinChannel.DoubleUp;
		}
		else if (round.JackpotWinAmount > 0)
		{
			ledger.LastWinChannel = WinChannel.Jackpot;
		}
		else
		{
			ledger.LastWinChannel = WinChannel.BaseGame;
		}
		ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);

		await store.UpdateMachineLedgerAsync(ledger);
		await store.UpdateMachineSessionAsync(session);
		await store.SaveRoundAsync(round);

		if (cashoutCredits > 0)
		{
			var profile = await RequireProfileAsync(round.UserId);
			profile.TotalWins++;
			await store.UpdateProfileAsync(profile);
		}

		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = round.UserId,
			Amount = cashoutCredits,
			BalanceAfter = session.MachineCredits,
			TransactionType = cashoutCredits > 0 ? "DoubleUpCashout" : "DoubleUpLoss",
			ReferenceId = round.RoundId.ToString("N"),
			CreatedUtc = DateTime.UtcNow
		});
	}

	private static PresentationNoiseDto GenerateNoise(ulong seed, int roundIndex)
	{
		var plan = PresentationNoiseGenerator.Build(seed, roundIndex);
		return new PresentationNoiseDto(plan.SuspenseMs, plan.RevealMs, plan.FlipFrames, plan.PulseFrames);
	}
}
