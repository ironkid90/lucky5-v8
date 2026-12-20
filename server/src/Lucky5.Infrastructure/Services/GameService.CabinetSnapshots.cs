namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using System.Globalization;

public sealed partial class GameService
{
	public async Task<CabinetSnapshotDto> GetCabinetSnapshotAsync(Guid userId, int machineId, CancellationToken cancellationToken)
	{
		await ReleaseStakeAsync(userId, machineId, null, expiredOnly: true, cancellationToken);
		return await store.ExecuteAtomicallyAsync(
			() => BuildCabinetSnapshotAsync(userId, machineId, null, cancellationToken), cancellationToken);
	}

	private static CabinetSnapshotDto BuildCabinetSnapshot(
		Guid userId,
		Machine machine,
		MemberProfile profile,
		MachineSessionState session,
		MachineLedgerState ledger,
		ActiveRoundStateDto? activeRound,
		decimal lastPlayedStake,
		CabinetStateCursor cursor,
		DateTime serverTimeUtc,
		bool requiresFullSnapshot,
		string recoveryReason)
	{
		var gameState = BuildCabinetGameState(activeRound, session);
		var heldIndexes = activeRound?.HeldIndexes ?? [];
		var advisedHolds = BuildCabinetAdvisedHolds(gameState, activeRound);
		var heldSet = heldIndexes.ToHashSet();
		var handCards = (activeRound?.Cards ?? [])
			.Select((card, index) => ToCabinetCard(card, faceUp: true, held: heldSet.Contains(index)))
			.ToArray();
		var resultCards = (activeRound?.ResultCards ?? activeRound?.Cards ?? [])
			.Select((card, index) => ToCabinetCard(card, faceUp: true, held: heldSet.Contains(index)))
			.ToArray();
		var pendingWin = activeRound?.PendingWinAmount ?? 0m;
		var roundBet = activeRound?.BetAmount ?? 0m;
		var jackpot = SnapshotJackpots(ledger);
		var repeatStake = gameState == "idle" ? GetRepeatStake(machine, session, lastPlayedStake) : 0m;
		var message = BuildCabinetMessage(gameState, pendingWin, session, repeatStake);
		var doubleUpSession = activeRound?.DoubleUpSession;
		var bonusPresentation = BuildCabinetBonusPresentation(gameState, activeRound, doubleUpSession, pendingWin);

		return new CabinetSnapshotDto(
			SchemaVersion: CabinetSchemaVersion,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber,
			ServerTimeUtc: serverTimeUtc,
			Session: new CabinetSessionStateDto(
				SessionId: session.SessionId,
				AuthenticatedUserId: userId.ToString("D"),
				MachineId: machine.Id,
				IsMachineClosed: session.IsMachineClosed,
				CanCashOut: CanCashOut(session) && activeRound is null,
				IsArmed: activeRound is null && session.ReservedStake > 0m && session.ReservationId is not null,
				Visibility: "foreground",
				StartedAtUtc: session.CreatedUtc,
				LastSeenUtc: serverTimeUtc),
			Machine: new CabinetMachineStateDto(
				MachineId: machine.Id,
				Name: machine.Name,
				IsOpen: machine.IsOpen,
				MinBet: ToDecimalString(machine.MinBet),
				MaxBet: ToDecimalString(machine.MaxBet),
				MachineSerial: FirstNonEmpty(jackpot.MachineSerial, machine.MachineSerial),
				MachineSerie: FirstNonEmpty(jackpot.MachineSerie, machine.MachineSerie),
				MachineKent: FirstNonEmpty(jackpot.MachineKent, machine.VariantState.Contains("MachineKent") ? System.Text.Json.JsonDocument.Parse(machine.VariantState).RootElement.GetProperty("MachineKent").GetString() ?? string.Empty : string.Empty),
				FirstRechargeCredit: ToDecimalString(machine.FirstRechargeCredit),
				SecondRechargeCredit: ToDecimalString(machine.SecondRechargeCredit),
				FirstRechargeBonus: ToDecimalString(machine.FirstRechargeBonus),
				SecondRechargeBonus: ToDecimalString(machine.SecondRechargeBonus),
				Paytable: new Dictionary<string, decimal>(Rules),
                BetIncrement: ToDecimalString(machine.BetIncrement),
                CloseThreshold: ToDecimalString(machine.CloseThreshold)),
			Variant: new CabinetVariantRefDto(
				VariantId: CabinetVariantId,
				VariantSchemaVersion: CabinetVariantSchemaVersion,
				PaytableHash: CabinetPaytableHash,
				DisplayName: "Lucky5 Classic",
				CabinetSkinId: "lebanese_retro_v1",
				PresentationProfileId: "retro_cabinet_v1"),
			GameState: gameState,
			Credits: new CabinetCreditsDto(
				MachineCredits: ToDecimalString(session.MachineCredits),
				WalletBalance: ToDecimalString(profile.WalletBalance),
				CreditBalance: ToDecimalString(profile.Credit),
				Stake: ToDecimalString(roundBet > 0m ? roundBet : session.ReservedStake),
				TotalCashIn: ToDecimalString(session.TotalCashIn),
				CashOutThreshold: ToDecimalString(session.TotalCashIn * 2m),
				PendingWinAmount: ToDecimalString(pendingWin),
				ReservedStake: ToDecimalString(session.ReservedStake),
				ReservationId: session.ReservationId,
				ReservationExpiresUtc: session.ReservationExpiresUtc,
				LastPlayedStake: ToDecimalString(lastPlayedStake),
				RepeatStake: ToDecimalString(repeatStake)),
			Hand: new CabinetHandDto(
				Cards: handCards,
				ResultCards: resultCards,
				HeldIndexes: heldIndexes,
				RoundId: activeRound?.RoundId,
				AdvisedHolds: advisedHolds),
			Evaluation: new CabinetEvaluationDto(
				HandRank: NormalizeCabinetHandRank(activeRound?.HandRank),
				WinAmount: ToDecimalString(pendingWin),
				JackpotWon: ToDecimalString(activeRound?.JackpotWinAmount ?? 0m),
				DoubleUpAvailable: activeRound?.DoubleUpAvailable ?? false,
				Message: message),
			DoubleUp: new CabinetDoubleUpDto(
				Active: gameState == "double_up",
				CurrentAmount: ToDecimalString(doubleUpSession?.CurrentAmount ?? pendingWin),
				SwitchesRemaining: doubleUpSession?.SwitchesRemaining ?? 0,
				IsNoLoseActive: doubleUpSession?.IsNoLoseActive ?? false,
				IsLucky5Active: doubleUpSession?.IsLucky5Active ?? false,
				CurrentRoundIndex: doubleUpSession?.CurrentRoundIndex ?? 0,
				Status: BuildCabinetDoubleUpStatus(activeRound),
				RoundId: gameState == "double_up" ? activeRound?.RoundId : null,
				DealerCard: doubleUpSession?.DealerCard is null ? null : ToCabinetCard(doubleUpSession.DealerCard, faceUp: true, held: false),
				ChallengerCard: null,
				CardTrail: doubleUpSession?.CardTrail?.Select(card => ToCabinetCard(card, faceUp: true, held: false)).ToArray(),
				LuckyMultiplier: Math.Max(1, doubleUpSession?.LuckyMultiplier ?? 1),
				BoardHandRank: doubleUpSession?.BoardHandRank,
				BoardBonusAmount: ToDecimalString(doubleUpSession?.BoardBonusAmount ?? 0m),
				CurrentBonusAmount: ToDecimalString(doubleUpSession?.CurrentBonusAmount ?? 0m),
				SlotIndex: doubleUpSession?.SlotIndex ?? 0),
			Jackpot: new CabinetJackpotDto(
				FullHouse: ToDecimalString(jackpot.FullHouse),
				FullHouseRank: jackpot.FullHouseRank,
				FourOfAKindA: ToDecimalString(jackpot.FourOfAKindA),
				FourOfAKindB: ToDecimalString(jackpot.FourOfAKindB),
				ActiveFourOfAKindSlot: jackpot.ActiveFourOfAKindSlot == 0 ? "A" : "B",
				StraightFlush: ToDecimalString(jackpot.StraightFlush)),
			Buttons: BuildCabinetButtons(gameState, handCards.Length, session, activeRound, repeatStake > 0m, requiresFullSnapshot),
			Presentation: new CabinetPresentationStateDto(
				LayoutProfile: "portrait_720x1280",
				SkinId: "lebanese_retro_v1",
				Message: message,
				MessageTone: BuildCabinetMessageTone(gameState, pendingWin, requiresFullSnapshot),
				PacingProfile: "classic_arcade",
				Effects: BuildCabinetEffects(gameState, pendingWin, requiresFullSnapshot),
				Bonus: bonusPresentation),
			Recovery: new CabinetRecoveryStateDto(
				Connected: true,
				CommandsAllowed: !requiresFullSnapshot,
				RequiresFullSnapshot: requiresFullSnapshot,
				LastAppliedStateVersion: cursor.StateVersion,
				LastAppliedSequenceNumber: cursor.SequenceNumber,
				Reason: recoveryReason));
	}

	private static CabinetCardDto ToCabinetCard(PokerCardDto card, bool faceUp, bool held)
	{
		var rank = NormalizeCardRank(card.Rank, card.Code);
		var suit = NormalizeCardSuit(card.Suit, card.Code);
		var code = $"{rank}{suit}";
		return new CabinetCardDto(code, rank, suit, faceUp, held, $"cards/{code}");
	}

	private static CabinetBonusPresentationDto BuildCabinetBonusPresentation(
		string gameState,
		ActiveRoundStateDto? activeRound,
		DoubleUpStateDto? doubleUpSession,
		decimal pendingWin)
	{
		if (gameState == "double_up" && doubleUpSession?.IsLucky5Active == true)
		{
			return new CabinetBonusPresentationDto(
				Active: true,
				Kind: "lucky5",
				Card: TryBuildCabinetCardFromCode("5S"),
				Amount: ToDecimalString(doubleUpSession.CurrentAmount),
				FreeGameCount: 0,
				Message: "5 NEVER LOSE");
		}

		var handRank = NormalizeCabinetHandRank(activeRound?.HandRank);
		if (handRank == "FourOfAKind")
		{
			return new CabinetBonusPresentationDto(
				Active: true,
				Kind: "bonus_card",
				Card: FindRepeatedRankCabinetCard(activeRound?.ResultCards, 4),
				Amount: ToDecimalString(pendingWin),
				FreeGameCount: 0,
				Message: "4 OF A KIND BONUS");
		}

		return new CabinetBonusPresentationDto(
			Active: false,
			Kind: "free_games",
			Card: null,
			Amount: "0",
			FreeGameCount: 0,
			Message: "FREE GAMES BONUS");
	}

	private static CabinetCardDto? FindRepeatedRankCabinetCard(IReadOnlyList<PokerCardDto>? cards, int minimumCount)
	{
		if (cards is null || cards.Count == 0)
		{
			return null;
		}

		var repeated = cards
			.Select(card => new { Card = card, Rank = NormalizeCardRank(card.Rank, card.Code) })
			.GroupBy(item => item.Rank, StringComparer.OrdinalIgnoreCase)
			.FirstOrDefault(group => group.Count() >= minimumCount);

		return repeated is null
			? null
			: ToCabinetCard(repeated.First().Card, faceUp: true, held: false);
	}

	private static CabinetCardDto? TryBuildCabinetCardFromCode(string code)
	{
		try
		{
			return ToCabinetCard(ToCleanRoomDto(CleanRoomCard.FromCode(code)), faceUp: true, held: false);
		}
		catch
		{
			return null;
		}
	}

	private static string BuildCabinetGameState(ActiveRoundStateDto? activeRound, MachineSessionState session)
		=> activeRound?.Phase switch
		{
			"Dealt" => "hold",
			"Drawn" when activeRound.PendingWinAmount > 0m => "win",
			"Drawn" => "drawn",
			"DoubleUp" => "double_up",
			_ when session.IsMachineClosed => "closed",
			_ => "idle"
		};

	private static IReadOnlyList<int>? BuildCabinetAdvisedHolds(string gameState, ActiveRoundStateDto? activeRound)
	{
		if (gameState != "hold" || activeRound is null || activeRound.Cards.Count != 5)
		{
			return null;
		}

		try
		{
			var cards = activeRound.Cards.Select(ToCleanRoomCard).ToArray();
			return FiveCardDrawEngine.ComputeAdvisedHolds(cards);
		}
		catch
		{
			return [];
		}
	}

	private static CleanRoomCard ToCleanRoomCard(PokerCardDto card)
	{
		var code = !string.IsNullOrWhiteSpace(card.Code)
			? card.Code!
			: $"{NormalizeCardRank(card.Rank, card.Code)}{NormalizeCardSuit(card.Suit, card.Code)}";
		return CleanRoomCard.FromCode(code);
	}

	private static string BuildCabinetDoubleUpStatus(ActiveRoundStateDto? activeRound)
		=> activeRound?.Phase == "DoubleUp" ? "started" : "none";

	private static string NormalizeCabinetHandRank(string? handRank)
	{
		if (string.IsNullOrWhiteSpace(handRank))
		{
			return "None";
		}

		return handRank.Trim().Replace(" ", string.Empty, StringComparison.Ordinal) switch
		{
			"Nothing" or "NoWin" or "HighCard" or "OnePair" => "None",
			"TwoPair" => "TwoPair",
			"ThreeOfAKind" => "ThreeOfAKind",
			"Straight" => "Straight",
			"Flush" => "Flush",
			"FullHouse" => "FullHouse",
			"FourOfAKind" => "FourOfAKind",
			"StraightFlush" => "StraightFlush",
			"RoyalFlush" => "RoyalFlush",
			_ => "None"
		};
	}

	private static IReadOnlyList<CabinetButtonStateDto> BuildCabinetButtons(string gameState, int cardCount, MachineSessionState session, ActiveRoundStateDto? activeRound, bool canRepeat, bool recoveryRequired)
	{
		var enabled = BuildCabinetEnabledButtonSet(gameState, cardCount, session, activeRound, canRepeat, recoveryRequired);
		string[] buttonIds =
		[
			"menu", "bet", "deal_draw", "cancel_hold", "hold_0", "hold_1", "hold_2", "hold_3", "hold_4",
			"big", "small", "double_up_switch", "take_half", "take_score", "cash_in", "cash_out", "reset_machine", "back_to_lobby", "logout"
		];

		return buttonIds
			.Select(id => new CabinetButtonStateDto(id, enabled.Contains(id), true, false, enabled.Contains(id) ? string.Empty : BuildButtonDisabledReason(id, gameState, recoveryRequired)))
			.ToArray();
	}

	private static HashSet<string> BuildCabinetEnabledButtonSet(string gameState, int cardCount, MachineSessionState session, ActiveRoundStateDto? activeRound, bool canRepeat, bool recoveryRequired)
	{
		var buttons = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "menu", "back_to_lobby", "logout" };
		if (recoveryRequired)
		{
			return buttons;
		}

		if (gameState == "hold")
		{
			for (var index = 0; index < Math.Min(5, cardCount); index++)
			{
				buttons.Add($"hold_{index}");
			}

			buttons.Add("cancel_hold");
			buttons.Add("deal_draw");
		}
		else if (gameState is "win" or "double_up")
		{
			var doubleUpControlsAvailable = gameState == "double_up" || (activeRound?.PendingWinAmount ?? 0m) > 0m;
			if (doubleUpControlsAvailable)
			{
				buttons.Add("big");
				buttons.Add("small");
				if (CanSwitchDoubleUpDealer(gameState, activeRound))
				{
					buttons.Add("double_up_switch");
					buttons.Add("bet");
				}
			}

			buttons.Add("take_score");
			if (doubleUpControlsAvailable && (activeRound?.PendingWinAmount ?? 0m) > 1m && activeRound?.TakeHalfUsed != true)
			{
				buttons.Add("take_half");
			}
		}
		else if (gameState == "idle")
		{
			buttons.Add("bet");
			buttons.Add("cash_in");
			if (canRepeat)
				buttons.Add("deal_draw");
			if (!session.IsMachineClosed && session.ReservedStake > 0m && session.ReservationId.HasValue)
			{
				buttons.Add("deal_draw");
				buttons.Add("cancel_hold");
				// The Full House jackpot rank can only be adjusted via HOLD[0]
				// AFTER a bet has been placed (armed state). In the backend snapshot,
				// we enable it if the session has credits, but the frontend
				// provides the final 'armed' gate.
				buttons.Add("hold_0");
			}
		}
		else if (gameState == "closed")
		{
			buttons.Add("take_score");
		}

		if (CanCashOut(session) && activeRound is null)
		{
			buttons.Add("cash_out");
			buttons.Add("take_score");
		}

		return buttons;
	}

	private static bool CanSwitchDoubleUpDealer(string gameState, ActiveRoundStateDto? activeRound)
		=> gameState == "double_up" && (activeRound?.DoubleUpSession?.SwitchesRemaining ?? 0) > 0;

	private static string BuildButtonDisabledReason(string buttonId, string gameState, bool recoveryRequired)
	{
		if (recoveryRequired && buttonId is not ("menu" or "back_to_lobby" or "logout"))
		{
			return "recovery_required";
		}

		return $"disabled_in_{gameState}";
	}

	private static string BuildCabinetMessageTone(string gameState, decimal pendingWin, bool recoveryRequired)
	{
		if (recoveryRequired)
		{
			return "recovery";
		}

		if (pendingWin > 0m || gameState is "win" or "double_up")
		{
			return "win";
		}

		return gameState == "closed" ? "warning" : "normal";
	}

	private static IReadOnlyList<string> BuildCabinetEffects(string gameState, decimal pendingWin, bool recoveryRequired)
	{
		var effects = new List<string>();
		if (recoveryRequired) effects.Add("recovery_overlay");
		if (pendingWin > 0m) effects.Add("win_lamps");
		if (gameState == "closed") effects.Add("machine_closed");
		return effects;
	}

	private static IReadOnlyDictionary<string, object?> BuildCabinetEventPayload(string commandType, CabinetSnapshotDto snapshot)
		=> new Dictionary<string, object?>
		{
			["command_type"] = NormalizeCabinetCommandType(commandType),
			["state_version"] = snapshot.StateVersion,
			["sequence_number"] = snapshot.SequenceNumber,
			["snapshot"] = snapshot
		};

	private static string BuildCabinetMessage(string gameState, decimal pendingWin, MachineSessionState session, decimal repeatStake)
	{
		return gameState switch
		{
			"idle" when session.MachineCredits <= 0m && session.ReservedStake <= 0m => "INSERT COIN",
			"idle" when session.ReservedStake > 0m => "PRESS DEAL",
			"idle" when repeatStake > 0m => "PRESS DEAL TO REPEAT",
			"idle" => "PLACE YOUR BET",
			"dealing" => "SELECT HOLDS",
			"drawn" when pendingWin > 0m => "WIN BONUS",
			"drawn" => "NO WIN",
			"double_up" => "BIG OR SMALL",
			"closed" => "TAKE SCORE",
			_ => "READY"
		};
	}
}
