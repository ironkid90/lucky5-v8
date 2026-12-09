namespace Lucky5.Infrastructure.Services;

using System.Text.Json;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Application.Requests;

public sealed partial class GameService
{
	public Task<DealResultDto> DealAsync(Guid userId, DealRequest request, CancellationToken cancellationToken)
        => DealWithSessionGateAsync(userId, request, initializeAdvisedHolds: false, cancellationToken);

	private Task<DealResultDto> DealWithSessionGateAsync(Guid userId, DealRequest request, bool initializeAdvisedHolds, CancellationToken cancellationToken)
        => WithSessionGateAsync(userId, request.MachineId, cancellationToken, async () =>
        {
            var session = await RequireMachineSessionAsync(userId, request.MachineId, true);
            if (request.ReservationId is Guid id && session.ReservationDealResults.TryGetValue(id, out var json))
            {
                // Cabinet retries replay the original receipt by command ID. A new opt-in
                // cannot initialize holds for a hand that has already been dealt.
                if (initializeAdvisedHolds)
                    throw new InvalidOperationException("Reservation already dealt. Restore the active hand to confirm holds.");
                var replay = JsonSerializer.Deserialize<DealResultDto>(json, CabinetJsonOptions)!;
                if (replay.BetAmount != request.BetAmount) throw new InvalidOperationException("Reservation retry amount conflicts");
                return replay;
            }
            return await DealCoreAsync(userId, request, initializeAdvisedHolds, cancellationToken);
        });

	private Task<DealResultDto> RepeatDealAsync(Guid userId, int machineId, decimal expectedStake, bool initializeAdvisedHolds, CancellationToken cancellationToken)
		=> WithSessionGateAsync(userId, machineId, cancellationToken, async () =>
		{
			var machine = await RequireMachineAsync(machineId);
			var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: true);
			var latestRound = await store.GetLatestRoundAsync(userId, machineId);
			var stake = GetRepeatStake(machine, session, latestRound?.BetAmount ?? 0m);
			if (stake == 0m || stake != expectedStake)
				throw new InvalidOperationException("Last stake is unavailable. Press BET to select a wager.");

			return await DealCoreAsync(userId, new DealRequest(machineId, stake), initializeAdvisedHolds, cancellationToken);
		});

	private static decimal GetRepeatStake(Machine machine, MachineSessionState session, decimal previousStake)
		=> machine.IsOpen && !session.IsMachineClosed && session.ReservedStake == 0m
			&& MachineWagerRules.IsAllowedStake(machine, previousStake, session.MachineCredits)
			? previousStake
			: 0m;

	private async Task<DealResultDto> DealCoreAsync(Guid userId, DealRequest request, bool initializeAdvisedHolds, CancellationToken cancellationToken)
	{
		var machine = await RequireMachineAsync(request.MachineId);
		var session = await RequireMachineSessionAsync(userId, request.MachineId, createIfMissing: true);

		if (session.IsMachineClosed)
			throw new InvalidOperationException("Machine is closed - cash out to wallet before continuing");

        if (session.ReservedStake > 0m && session.ReservationExpiresUtc <= DateTime.UtcNow)
            await ReleaseStakeCoreAsync(session, "expired");
        if (request.ReservationId.HasValue && (session.ReservedStake <= 0m || request.ReservationId != session.ReservationId))
            throw new InvalidOperationException("Reservation expired, cancelled, or not owned by this session");
        if (await HasRecoverableRoundAsync(userId, request.MachineId))
            throw new InvalidOperationException("Complete the active round before dealing again");
		if (session.ReservedStake > 0m)
		{
			if (request.ReservationId is null || request.ReservationId != session.ReservationId || session.ReservedStake != request.BetAmount)
				throw new InvalidOperationException("A different stake is already reserved for this machine session");
			request = request with { BetAmount = session.ReservedStake };
		}

        if (!machine.IsOpen || !MachineWagerRules.IsAllowedStake(machine, request.BetAmount, session.MachineCredits + session.ReservedStake))
            throw new InvalidOperationException("Bet amount is outside machine limits or available credits");

		ulong seed;
		int active4kSlot;
		PolicyDistributionMode policyMode;
		MachinePolicyState policyState;

		var ledger = await RequireMachineLedgerAsync(machine.Id);

		seed = entropyGenerator.CreateSeed(userId, machine.Id, request.BetAmount, ledger);
		policyState = BuildMachinePolicyState(ledger);

		var policyResolution = MachinePolicy.ResolvePolicy(policyState, seed);
		policyMode = policyResolution.DistributionMode;
		if (session.CounterplayScore >= 3 && policyMode == PolicyDistributionMode.Cold)
		{
			policyMode = PolicyDistributionMode.Neutral;
		}

		ledger.CapitalIn += request.BetAmount;
		ledger.RoundCount++;
		ledger.RoundsSinceMediumWin++;
		ledger.RoundsSinceLucky5Hit++;
		if (ledger.CooldownRoundsRemaining > 0) ledger.CooldownRoundsRemaining--;
		ledger.LastRoundUtc = DateTime.UtcNow;
		ledger.LastDistributionMode = policyMode switch
		{
			PolicyDistributionMode.Cold => DistributionMode.Cold,
			PolicyDistributionMode.Hot => DistributionMode.Hot,
			_ => DistributionMode.Neutral
		};
		active4kSlot = (ledger.RoundCount % 2 == 0) ? (int)(seed % 2) : 1 - (int)(seed % 2);
		ledger.ActiveFourOfAKindSlot = active4kSlot;
		// Only the currently-starred Four-of-a-Kind jackpot accrues this round.
		// The non-starred side is frozen — matching the UI rule that the red *
		// marks the sole jackpot able to both grow and pay this round.
		ProgressivePools.Contribute(ledger, EngineCfg, active4kSlot);
		ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);

		await store.UpdateMachineLedgerAsync(ledger);

		var engine = CabinetVariantFactory.GetEngine(machine.GameId);
		var standardDeck = engine.BuildDeck().ToArray();
		var alteredDeck = MachinePolicy.AlterDeck(standardDeck, policyMode, seed, policyState.ConsecutiveLosses);
		var shuffledDeck = FiveCardDrawEngine.ShuffleDeck(seed, "hand", alteredDeck);
		var hand = shuffledDeck.Take(5).ToArray();
		var drawState = FiveCardDrawState.Create(seed, shuffledDeck.ToArray(), hand);
		var advisedHolds = FiveCardDrawEngine.ComputeAdvisedHolds(hand);
		if (initializeAdvisedHolds && advisedHolds.Length > 0)
		{
			// Store the default in the new round so a replay or restore never needs to reapply it.
			var mask = BuildHoldMask(advisedHolds);
			drawState = FiveCardDrawEngine.Reduce(drawState, new RoundAction(RoundActionKind.SetHoldMask, HoldMask: mask));
		}

		if (session.ReservedStake == 0m) session.MachineCredits -= request.BetAmount;
		session.ReservedStake = 0m;
		session.ReservationId = null;
		session.ReservationExpiresUtc = null;
		session.ReservationStatus = "consumed";
		session.LastUpdatedUtc = DateTime.UtcNow;
		await store.UpdateMachineSessionAsync(session);

		var cards = hand.Select(c => c.ToLegacyPokerCard()).ToList();

		var round = new GameRound
		{
			UserId = userId,
			MachineId = request.MachineId,
            RulesVersion = MachineWagerRules.Version,
            CloseThresholdAtDeal = machine.CloseThreshold,
            VariantAtDeal = machine.GameId,
			BetAmount = request.BetAmount,
			InitialCards = cards,
			FinalCards = cards,
			PolicyMode = policyMode,
			RoundEntropySeed = seed,
			CleanRoomState = drawState,
			ActiveFourOfAKindSlotAtDeal = active4kSlot
		};

		await store.SaveRoundAsync(round);

		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, request.MachineId);

		var profile = await RequireProfileAsync(userId);
		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = -request.BetAmount,
			TransactionType = "Bet",
			ReferenceId = round.RoundId.ToString("N"),
			BalanceAfter = profile.WalletBalance, // Technically wallet doesn't change here, just reference
			CreatedUtc = DateTime.UtcNow
		});

		var jackpots = SnapshotJackpots(ledger);

		stateCache.InvalidateActiveRound(userId, request.MachineId);
		stateCache.InvalidateMachineSession(userId, request.MachineId);
		var result = new DealResultDto(round.RoundId, cards.Select(ToDto).ToArray(), request.BetAmount, session.MachineCredits, jackpots, advisedHolds,
			AceCard: false,
			AceMultiplier: 0,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber);
        if (request.ReservationId is Guid reservationId)
        {
            session.ReservationDealResults[reservationId] = JsonSerializer.Serialize(result, CabinetJsonOptions);
            await store.UpdateMachineSessionAsync(session);
        }
        return result;
	}

	public async Task<DrawResultDto> DrawAsync(Guid userId, DrawRequest request, CancellationToken cancellationToken)
	{
		// Discover the machine for the gate key, then re-load and re-validate the
		// round inside the gate (concurrent state may have changed in between).
		var probe = await store.GetRoundAsync(request.RoundId);
		if (probe == null || probe.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		return await WithSessionGateAsync(userId, probe.MachineId, cancellationToken,
			() => DrawCoreAsync(userId, request, cancellationToken));
	}

	private async Task<DrawResultDto> DrawCoreAsync(Guid userId, DrawRequest request, CancellationToken cancellationToken)
	{
		var round = await store.GetRoundAsync(request.RoundId);
		if (round == null || round.UserId != userId)
			throw new KeyNotFoundException("Round not found");
		if (round.IsCompleted)
			throw new InvalidOperationException("Round already completed");
		if (round.CleanRoomState is null)
			throw new InvalidOperationException("Clean-room state not initialized");
		if (round.CleanRoomState.Phase != RoundPhase.Dealt)
			throw new InvalidOperationException("Draw already completed for this round");

		var session = await RequireMachineSessionAsync(userId, round.MachineId, createIfMissing: false);
		if (session.IsMachineClosed)
			throw new InvalidOperationException("Machine is closed - cash out to wallet before continuing");

		// Last-hand: draw ante is deducted from remaining credits (may be 0 if all consumed by deal)
		var drawAnte = MachineWagerRules.DrawAnte(round.BetAmount, session.MachineCredits);
		if (drawAnte > 0)
		{
			session.MachineCredits -= drawAnte;
		}
		session.LastUpdatedUtc = DateTime.UtcNow;

		var ledger = await RequireMachineLedgerAsync(round.MachineId);
		ledger.CapitalIn += drawAnte;
		// Draw-phase jackpot contribution honors the deal-time starred slot.
		// This keeps "only the starred 4OAK grows this round" consistent across
		// both the deal bet and the draw bet even if the ledger's live active
		// slot has since rotated to a new value for the next deal.
		ProgressivePools.Contribute(ledger, EngineCfg, round.ActiveFourOfAKindSlotAtDeal);
		ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);

		await store.UpdateMachineLedgerAsync(ledger);

		var profile = await RequireProfileAsync(userId);
		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = -drawAnte,
			BalanceAfter = session.MachineCredits, // Represents machine credits context here
			TransactionType = "DrawBet",
			ReferenceId = round.RoundId.ToString("N"),
			CreatedUtc = DateTime.UtcNow
		});

		var holdMask = new bool[5];
		foreach (var idx in request.HoldIndexes)
			if (idx >= 0 && idx < 5)
				holdMask[idx] = true;

		UpdateCounterplay(session, AssessCounterplay(round.CleanRoomState.Hand, request.HoldIndexes));

		var machine = await RequireMachineAsync(round.MachineId);
		var engine = CabinetVariantFactory.GetEngine(round.VariantAtDeal ?? machine.GameId);

		var state = FiveCardDrawEngine.Reduce(round.CleanRoomState, new RoundAction(RoundActionKind.SetHoldMask, HoldMask: holdMask));
		state = FiveCardDrawEngine.Reduce(state, new RoundAction(RoundActionKind.Draw));

		var evaluation = engine.EvaluateHand(state.Hand);
		var basePayout = FiveCardDrawEngine.ResolvePayout(evaluation, (int)round.BetAmount,
			(round.VariantAtDeal ?? machine.GameId) == 2 ? PaytableProfile.WildWitch : PaytableProfile.Lebanese);

		var specialRules = EngineCfg.ResolvedSpecialRules;
		var aceCard = state.Hand.FirstOrDefault(c => c.Rank == 14);
		var aceMultiplier = basePayout > 0 && aceCard.Rank == 14
			? Math.Max(1, specialRules.BaseGameAceWinMultiplier)
			: 1;
		if (basePayout > 0 && aceCard.Rank == 14 && aceMultiplier > 1)
		{
			basePayout *= aceMultiplier;
			round.AceCard = aceCard.ToLegacyPokerCard();
			round.AceMultiplier = aceMultiplier;
			round.AceMultiplierFired = true;
		}
		else
		{
			round.AceCard = null;
			round.AceMultiplier = 1;
			round.AceMultiplierFired = false;
		}

		decimal payoutScale;

		var scaleState = BuildMachinePolicyState(ledger);
		var policyResolution = MachinePolicy.ResolvePolicy(scaleState, round.RoundEntropySeed);
		payoutScale = policyResolution.ForTier(MachinePolicy.ClassifyHand(evaluation.Category));
		ledger.LastPayoutScale = payoutScale;

		var payout = basePayout > 0 ? (int)Math.Round(basePayout * payoutScale, MidpointRounding.AwayFromZero) : 0;
		var handRankName = MapHandCategory(evaluation);
		var finalCards = state.Hand.Select(c => c.ToLegacyPokerCard()).ToList();

		round.FinalCards = finalCards;
		round.HandRank = handRankName;
		round.WinAmount = payout;
		round.IsCompleted = true;
		round.CleanRoomState = state;
		round.DrawAttempts++;

        var initialCards = round.InitialCards.Select(ConvertToCleanRoomCard).ToArray();
        round.IsKent = (round.VariantAtDeal ?? machine.GameId) == 1 && FiveCardDrawEngine.IsKentDeal(initialCards);
        if (round.IsKent) ledger.KentStreak++;
        var awardKent = round.IsKent && ledger.KentStreak >= 3;

        decimal jackpotWon = 0;
		if (payout > 0)
		{
			ledger.CapitalOut += payout;
			ledger.BaseCapitalOut += basePayout;
			ledger.ConsecutiveLosses = 0;
			ledger.LastWinChannel = WinChannel.BaseGame;
			if (MachinePolicy.ClassifyHand(evaluation.Category) >= PayoutTier.Medium)
				ledger.RoundsSinceMediumWin = 0;
			ledger.CooldownRoundsRemaining = MachinePolicy.ComputeCooldownLength(evaluation.Category, round.RoundEntropySeed);

			if (!awardKent && evaluation.Category == HandCategory.FullHouse
				&& evaluation.Tiebreak[0] == ledger.JackpotFullHouseRank
				&& ledger.JackpotFullHouse > payout)
			{
				jackpotWon = ledger.JackpotFullHouse;
				ledger.JackpotFullHouse = EngineCfg.JackpotFullHouseStart;
				// Rotate Full House rank: 2-14, wrap around
				ledger.JackpotFullHouseRank = ledger.JackpotFullHouseRank >= 14 ? 2 : ledger.JackpotFullHouseRank + 1;
			}
			else if (!awardKent && evaluation.Category == HandCategory.FourOfAKind && round.ActiveFourOfAKindSlotAtDeal == 0 && ledger.JackpotFourOfAKindA > payout)
			{
				jackpotWon = ledger.JackpotFourOfAKindA;
				ledger.JackpotFourOfAKindA = EngineCfg.JackpotFourOfAKindStart;
			}
			else if (!awardKent && evaluation.Category == HandCategory.FourOfAKind && round.ActiveFourOfAKindSlotAtDeal == 1 && ledger.JackpotFourOfAKindB > payout)
			{
				jackpotWon = ledger.JackpotFourOfAKindB;
				ledger.JackpotFourOfAKindB = EngineCfg.JackpotFourOfAKindStart;
			}
			else if (!awardKent && evaluation.Category == HandCategory.StraightFlush && ledger.JackpotStraightFlush > payout)
			{
				jackpotWon = ledger.JackpotStraightFlush;
				ledger.JackpotStraightFlush = EngineCfg.JackpotStraightFlushStart;
			}
			// Note: Royal Flush pays base paytable only — no jackpot. The 1000x is already massive.


			if (jackpotWon > 0)
			{
				var netJackpot = jackpotWon - payout;
				ledger.CapitalOut += netJackpot;
				ledger.JackpotCapitalOut += netJackpot;
				ledger.LastWinChannel = WinChannel.Jackpot;
			}
			ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);
		}
		else
		{
			ledger.ConsecutiveLosses++;
			ledger.LastWinChannel = WinChannel.None;
			ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);
		}

		if (jackpotWon > 0)
		{
			payout = (int)jackpotWon;
		}

        if (awardKent)
        {
            jackpotWon = ledger.JackpotKent;
            ledger.JackpotKent = EngineCfg.JackpotKentStart;
            ledger.KentStreak = 0;
            var increment = Math.Max(jackpotWon - payout, 0m);
            ledger.CapitalOut += increment;
            ledger.JackpotCapitalOut += increment;
            ledger.LastWinChannel = WinChannel.Jackpot;
            ledger.NetSinceLastClose = Math.Max(ledger.CapitalIn - ledger.CapitalOut, 0m);
            payout = Math.Max((int)jackpotWon, payout);
        }
		round.KentStreak = ledger.KentStreak;

		// SERIE: increments every round, visible counter on cabinet
		ledger.MachineSerie = (int.Parse(string.IsNullOrEmpty(ledger.MachineSerie) ? "0" : ledger.MachineSerie) + 1).ToString();

		session.IsMachineClosed = session.MachineCredits >= (round.CloseThresholdAtDeal ?? machine.CloseThreshold);

		round.WinAmount = payout;
		round.OriginalWinAmount = payout;
		round.JackpotWinAmount = jackpotWon;

		bool doubleUpAvailable = payout > 0;
		round.DoubleUpOffered = doubleUpAvailable;

		await store.UpdateMachineLedgerAsync(ledger);
		await store.UpdateMachineSessionAsync(session);
		await store.SaveRoundAsync(round);

		var cursor = await store.AdvanceCabinetStateCursorAsync(userId, round.MachineId);

		var jackpots = SnapshotJackpots(ledger);

		stateCache.InvalidateActiveRound(userId, round.MachineId);
		stateCache.InvalidateMachineSession(userId, round.MachineId);
		return new DrawResultDto(round.RoundId, finalCards.Select(ToDto).ToArray(), handRankName, payout, session.MachineCredits, jackpotWon, jackpots, doubleUpAvailable, cursor.StateVersion, cursor.SequenceNumber, drawAnte);
	}

	private static int AssessCounterplay(CleanRoomCard[] hand, int[] holdIndexes)
	{
		var advised = FiveCardDrawEngine.ComputeAdvisedHolds(hand);
		var advisedSet = advised.ToHashSet();
		var actualSet = holdIndexes.Where(i => i >= 0 && i < 5).ToHashSet();
		var evaluation = FiveCardDrawEngine.EvaluateHand(hand);
		var delta = advisedSet.Except(actualSet).Count() + actualSet.Except(advisedSet).Count();

		if (evaluation.Category is HandCategory.FourOfAKind or HandCategory.FullHouse or HandCategory.Flush or HandCategory.Straight)
		{
			if (delta > 0) return 3;
		}
		if (evaluation.Category == HandCategory.ThreeOfAKind && actualSet.Count < 3)
		{
			return 2;
		}
		if (delta >= 4) return 2;
		if (delta >= 2) return 1;
		return -1;
	}

	private static void UpdateCounterplay(MachineSessionState session, int delta)
	{
		session.CounterplayScore = Math.Clamp(session.CounterplayScore + delta, 0, 10);
		session.LastUpdatedUtc = DateTime.UtcNow;
	}
}
