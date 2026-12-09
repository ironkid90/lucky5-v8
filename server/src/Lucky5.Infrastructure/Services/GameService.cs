namespace Lucky5.Infrastructure.Services;

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Application.Interfaces;

public sealed partial class GameService(IDataStore store, IEntropyGenerator entropyGenerator, IMachineStateCache stateCache, ISpectatorTracker spectatorTracker) : IGameService
{
	private const decimal CashInUnit = 200_000m;
	private const decimal MaxSessionCashIn = 1_000_000m;
	private const string CabinetSchemaVersion = "cabinet.v1";
	private const string CabinetVariantId = "lucky5.classic";
	private const string CabinetVariantSchemaVersion = "variant.v1";
	private const string CabinetPaytableHash = "sha256:cbe816c3eaa3d13cf0a55850ffb27140b856a35015a8fd44d41bd507babdb196";
	private const int CabinetReplayMaxEvents = 128;
	private static readonly EngineConfig EngineCfg = EngineConfig.Default;
	private static readonly ConcurrentDictionary<string, SemaphoreSlim> CabinetCommandLocks = new(StringComparer.OrdinalIgnoreCase);
	private static readonly ConcurrentDictionary<Guid, DoubleUpStartLock> DoubleUpStartLocks = new();
	// Per-(user, machine) mutation gate. All credit/round-mutating entry points
	// (cash-in/out, deal, draw, double-up lifecycle, reset) serialize on this gate
	// so concurrent requests — double-clicks, network retries, multi-tab play, hub
	// and REST paths racing — can never interleave read-modify-write sequences on
	// the shared session/round/ledger entities. Without this, two concurrent
	// TakeHalf or cashout calls both pass their guard checks and double-pay.
	// Gates are reference-counted and evicted at zero so a long-running process
	// does not accumulate one semaphore per historical user-machine pair.
	private static readonly ConcurrentDictionary<string, SessionMutationGate> SessionMutationGates = new(StringComparer.Ordinal);

	private sealed class SessionMutationGate
	{
		public SemaphoreSlim Gate { get; } = new(1, 1);
		public object SyncRoot { get; } = new();
		public int ReferenceCount { get; set; }
	}

	private static string SessionGateKey(Guid userId, int machineId) => $"{userId:N}:{machineId}";

	private async Task<T> WithSessionGateAsync<T>(Guid userId, int machineId, CancellationToken cancellationToken, Func<Task<T>> action, bool enforceSeat = true)
	{
		var key = SessionGateKey(userId, machineId);
		SessionMutationGate gate;
		while (true)
		{
			gate = SessionMutationGates.GetOrAdd(key, static _ => new SessionMutationGate());
			lock (gate.SyncRoot)
			{
				if (SessionMutationGates.TryGetValue(key, out var current) && ReferenceEquals(current, gate))
				{
					gate.ReferenceCount++;
					break;
				}
				// Lost a removal race — the fetched gate is being disposed; retry
				// to pick up (or create) the live one.
			}
		}

		try
		{
			await gate.Gate.WaitAsync(cancellationToken);
			try
			{
				return await store.ExecuteAtomicallyAsync(async () =>
                {
                    if (enforceSeat && store.UsesDurableSeats
                        && (await store.GetSeatAsync(machineId) is not { } seat || seat.UserId != userId
                            || seat.ExpiresUtc <= DateTime.UtcNow))
                        throw new InvalidOperationException("Join the active machine seat before playing");
                    return await action();
                }, cancellationToken);
			}
			finally
			{
				gate.Gate.Release();
			}
		}
		finally
		{
			var dispose = false;
			lock (gate.SyncRoot)
			{
				gate.ReferenceCount--;
				if (gate.ReferenceCount == 0)
				{
					SessionMutationGates.TryRemove(key, out _);
					dispose = true;
				}
			}
			if (dispose)
			{
				gate.Gate.Dispose();
			}
		}
	}
	private static readonly JsonSerializerOptions CabinetJsonOptions = new(JsonSerializerDefaults.Web)
	{
		PropertyNameCaseInsensitive = true
	};

	private sealed class DoubleUpStartLock
	{
		public SemaphoreSlim Gate { get; } = new(1, 1);
		public object SyncRoot { get; } = new();
		public int ReferenceCount { get; set; }
	}

	private static readonly IReadOnlyList<OfferDto> DefaultOffers =
	[
		new(1, "Welcome Bonus", "First deposit bonus", 10),
		new(2, "Weekend Cashback", "5% cashback on losses", 5)
	];

	private static readonly Dictionary<string, decimal> Rules = new(StringComparer.OrdinalIgnoreCase)
	{
		["RoyalFlush"] = 1000,
		["StraightFlush"] = 300,
		["FourOfAKind"] = 120,
		["FullHouse"] = 20,
		["Flush"] = 14,
		["Straight"] = 10,
		["ThreeOfAKind"] = 6,
		["TwoPair"] = 4
	};

	public GameService(IDataStore store, IEntropyGenerator entropyGenerator)
		: this(store, entropyGenerator, new InMemoryMachineStateCache(new MachineCacheTtlOptions()), new SpectatorTracker())
	{
	}

	public Task<IReadOnlyList<string>> GetGamesAsync(CancellationToken cancellationToken)
		=> Task.FromResult<IReadOnlyList<string>>(["Lucky5", "VideoPoker"]);

	public async Task<IReadOnlyList<MachineListingDto>> GetMachinesAsync(CancellationToken cancellationToken)
		=> (await store.GetMachinesAsync())
			.Select(x => new MachineListingDto(x.Id, x.Name, x.IsOpen, x.MinBet, x.MaxBet, x.BetIncrement, CloseThreshold: x.CloseThreshold))
			.ToArray();

	public async Task<IReadOnlyList<MachineListingDto>> GetLobbyMachinesAsync(Guid userId, CancellationToken cancellationToken)
	{
		var machines = (await store.GetMachinesAsync())
			.OrderBy(machine => machine.Id)
			.ToArray();
		var allSessions = await store.GetAllMachineSessionsAsync();
		var result = new List<MachineListingDto>(machines.Length);

		foreach (var machine in machines)
		{
			var activeOccupantSession = allSessions.FirstOrDefault(s => s.MachineId == machine.Id && !s.IsMachineClosed && s.MachineCredits > 0m);
            var seat = store.UsesDurableSeats ? await store.GetSeatAsync(machine.Id) : null;
            bool isOccupied = store.UsesDurableSeats ? seat is not null : activeOccupantSession != null;
			// Occupancy-only: the occupant's identity is never resolved for lobby payloads
			// (see MachineListingDto's design note).
			DateTime? reservedUntil = seat?.ExpiresUtc ?? activeOccupantSession?.LastUpdatedUtc.AddMinutes(5);
			int idleSec = 0;
			if (reservedUntil.HasValue)
			{
				var remaining = (reservedUntil.Value - DateTime.UtcNow).TotalSeconds;
				idleSec = remaining > 0 ? (int)remaining : 0;
			}
			int spectatorCount = spectatorTracker.GetSpectatorCount(machine.Id);

			result.Add(new MachineListingDto(
				machine.Id,
				machine.Name,
				machine.IsOpen,
				machine.MinBet,
				machine.MaxBet,
				machine.BetIncrement,
				isOccupied,
				reservedUntil,
				idleSec,
				spectatorCount,
                machine.CloseThreshold));
		}

		return result;
	}

	public async Task<PlayerLobbyDto> GetLobbyAsync(Guid userId, CancellationToken cancellationToken)
	{
		var profile = await RequireProfileAsync(userId);
		var machines = (await store.GetMachinesAsync())
			.OrderBy(machine => machine.Id)
			.ToArray();
		var lobbyMachines = new List<PlayerLobbyMachineDto>(machines.Length);

		foreach (var machine in machines)
		{
			var ledger = await RequireMachineLedgerAsync(machine.Id);
			var session = await store.GetMachineSessionAsync(userId, machine.Id);
			var sessionDto = session is null
				? null
				: await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);
			var activeRound = await GetActiveRoundAsync(userId, machine.Id, cancellationToken);

			var allSessions = await store.GetAllMachineSessionsAsync();
			var activeOccupantSession = allSessions.FirstOrDefault(s => s.MachineId == machine.Id && !s.IsMachineClosed && s.MachineCredits > 0m);
            var seat = store.UsesDurableSeats ? await store.GetSeatAsync(machine.Id) : null;
            bool isOccupied = store.UsesDurableSeats ? seat is not null : activeOccupantSession != null;
			DateTime? reservedUntil = seat?.ExpiresUtc ?? activeOccupantSession?.LastUpdatedUtc.AddMinutes(5);
			int idleSec = 0;
			if (reservedUntil.HasValue)
			{
				var remaining = (reservedUntil.Value - DateTime.UtcNow).TotalSeconds;
				idleSec = remaining > 0 ? (int)remaining : 0;
			}
			int spectatorCount = spectatorTracker.GetSpectatorCount(machine.Id);

			lobbyMachines.Add(new PlayerLobbyMachineDto(
				machine.Id,
				machine.Name,
				machine.IsOpen,
				machine.MinBet,
				machine.MaxBet,
				SnapshotJackpots(ledger),
				ledger.ObservedRtp,
				ledger.LastDistributionMode.ToString(),
				ledger.RoundCount,
				sessionDto,
				activeRound,
				isOccupied,
				reservedUntil,
				idleSec,
				spectatorCount,
                machine.CloseThreshold));
		}

		return new PlayerLobbyDto(profile.UserId, profile.Username, profile.WalletBalance, profile.Credit, lobbyMachines);
	}

	public Task<DefaultRulesDto> GetDefaultRulesAsync(CancellationToken cancellationToken)
		=> Task.FromResult(new DefaultRulesDto(new Dictionary<string, decimal>(Rules)));

	public async Task<IReadOnlyList<OfferDto>> GetOffersAsync(CancellationToken cancellationToken)
	{
		var offers = await store.GetOffersAsync();
		if (offers.Count == 0)
		{
			return DefaultOffers;
		}

		return offers
			.Select(x => new OfferDto(x.Id, x.Title, x.Description, x.BonusAmount))
			.ToArray();
	}

	public async Task<JackpotInfoDto> ChangeJackpotRankAsync(int machineId, int rank, CancellationToken cancellationToken)
	{
		if (rank < 2 || rank > 14) throw new ArgumentException("Rank must be between 2 and 14");

		var ledger = await RequireMachineLedgerAsync(machineId);
		ledger.JackpotFullHouseRank = rank;
		await store.UpdateMachineLedgerAsync(ledger);

		return SnapshotJackpots(ledger);
	}

	public async Task<JackpotInfoDto> ChangeCabinetJackpotRankAsync(Guid userId, int machineId, int rank, CancellationToken cancellationToken)
	{
		var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: false);
		if (session.IsMachineClosed || session.ReservedStake <= 0m || session.ReservationId is null)
			throw new InvalidOperationException("Full House rank can only be changed from an active funded session");

		var activeRound = await GetActiveRoundAsync(userId, machineId, cancellationToken);
		if (activeRound is not null)
			throw new InvalidOperationException("Full House rank can only be changed before a round is dealt");

		var result = await ChangeJackpotRankAsync(machineId, rank, cancellationToken);
		InvalidateCaches(userId, machineId);
		return result;
	}

	public async Task<ActiveRoundStateDto?> GetActiveRoundAsync(Guid userId, int machineId, CancellationToken cancellationToken)
	{
		var cached = await stateCache.GetActiveRoundAsync(userId, machineId);
		if (cached is not null)
			return cached;

		var active = ProjectActiveRound(await store.GetLatestRoundAsync(userId, machineId));
		if (active is not null) stateCache.SetActiveRound(userId, machineId, active);
		return active;
	}

	private static ActiveRoundStateDto? ProjectActiveRound(GameRound? round)
	{
		if (round is null || !IsRoundRecoverable(round))
			return null;

		var state = round.CleanRoomState;
		if (state is null)
			return null;

		// Determine phase
		var duSession = round.DoubleUpSession;
		string phase;
		if (duSession is not null && !duSession.IsTerminal)
			phase = "DoubleUp";
		else if (duSession is not null && duSession.IsTerminal)
			phase = "DoubleUpEnded";
		else if (state.Phase == RoundPhase.Dealt)
			phase = "Dealt";
		else
			phase = "Drawn";

		var cards = round.InitialCards.Select(ToDto).ToArray();
		var resultCards = state.Hand.Select(ToCleanRoomDto).ToArray();

		// Held indexes (only meaningful during Dealt phase)
		var heldIndexes = phase == "Dealt"
			? state.Held
				.Select((held, idx) => held ? idx : -1)
				.Where(idx => idx >= 0)
				.ToArray()
			: Array.Empty<int>();

		// Double-up snapshot
		DoubleUpStateDto? duDto = null;
		if (duSession is not null)
		{
			var switchesRemaining = duSession.IsTerminal
				? 0
				: duSession.Options.MaxSwitchesPerRound - duSession.SwitchCountInRound;
			var multiplier = !duSession.IsNoLoseActive
				? 1
				: duSession.LuckyHitCount <= 1
					? duSession.Options.FirstLuckyMultiplier
					: duSession.Options.RepeatLuckyMultiplier;
			duDto = new DoubleUpStateDto(
				DealerCard: ToCleanRoomDto(duSession.DealerCard),
				CurrentAmount: duSession.CurrentAmount,
				SwitchesRemaining: switchesRemaining,
				IsNoLoseActive: duSession.IsNoLoseActive,
				LuckyMultiplier: multiplier,
				CurrentRoundIndex: duSession.CurrentRoundIndex,
				CardTrail: BuildCardTrail(duSession),
				IsLucky5Active: duSession.IsNoLoseActive,
				BoardHandRank: duSession.BoardHandRank?.ToString(),
				BoardBonusAmount: duSession.LastBoardBonusAmount,
				CurrentBonusAmount: duSession.BoardBonusTotal,
				SlotIndex: duSession.LastResolvedBoardSlotIndex);
		}

		return new ActiveRoundStateDto(
			RoundId: round.RoundId,
			MachineId: round.MachineId,
			BetAmount: round.BetAmount,
			Phase: phase,
			HandRank: round.HandRank,
			Cards: cards,
			ResultCards: resultCards,
			HeldIndexes: heldIndexes,
			PendingWinAmount: round.OutstandingAward,
			DoubleUpAvailable: round.OutstandingAward > 0,
			TakeHalfUsed: round.TakeHalfUsedOnCurrentStep,
			DoubleUpSession: duDto,
			JackpotWinAmount: round.JackpotWinAmount);
	}

	public async Task<object> GetMachineStateAsync(int machineId, CancellationToken cancellationToken, Guid? userId = null)
	{
		var ledger = await RequireMachineLedgerAsync(machineId);
		// Using some simplistic counts since we don't have direct access to all active rounds/sessions easily
		// in EF without a specific query. These properties are mainly for admin debugging.
		var activeRounds = 0; // Would require a specific repository method if really needed
		var activeSessions = 0; // Same here
		long stateVersion = 0;
		long sequenceNumber = 0;
		if (userId.HasValue)
		{
			var cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId.Value, machineId);
			stateVersion = cursor.StateVersion;
			sequenceNumber = cursor.SequenceNumber;
		}
		var result = new Dictionary<string, object>
		{
			["machineId"] = machineId,
			["activeRounds"] = activeRounds,
			["activeSessions"] = activeSessions,
			["observedRtp"] = ledger.ObservedRtp,
			["targetRtp"] = ledger.TargetRtp,
			["baseRtp"] = ledger.CapitalIn > 0 ? Math.Round(ledger.BaseCapitalOut / ledger.CapitalIn, 4) : 0m,
			["phase"] = ledger.LastDistributionMode.ToString(),
			["lastPayoutScale"] = ledger.LastPayoutScale,
			["consecutiveLosses"] = ledger.ConsecutiveLosses,
			["roundsSinceMediumWin"] = ledger.RoundsSinceMediumWin,
			["cooldownRemaining"] = ledger.CooldownRoundsRemaining,
			["netSinceLastClose"] = ledger.NetSinceLastClose,
			["roundsSinceLucky5Hit"] = ledger.RoundsSinceLucky5Hit,
			["jackpots"] = new
			{
				fullHouse = ledger.JackpotFullHouse,
				fullHouseRank = ledger.JackpotFullHouseRank,
				fourOfAKindA = ledger.JackpotFourOfAKindA,
				fourOfAKindB = ledger.JackpotFourOfAKindB,
				activeFourOfAKindSlot = ledger.ActiveFourOfAKindSlot,
				straightFlush = ledger.JackpotStraightFlush,
				machineSerial = ledger.MachineSerial,
				machineSerie = ledger.MachineSerie,
				machineKent = ledger.MachineKent
			},
			["timestampUtc"] = DateTime.UtcNow,
			["state_version"] = stateVersion,
			["sequence_number"] = sequenceNumber
		};
		return result;
	}

	public async Task<(long StateVersion, long SequenceNumber)> GetCabinetStateCursorAsync(Guid userId, int machineId, CancellationToken cancellationToken)
	{
		var cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, machineId);
		return (cursor.StateVersion, cursor.SequenceNumber);
	}

	public Task<object> ResetMachineAsync(Guid userId, int machineId, CancellationToken cancellationToken)
		=> WithSessionGateAsync(userId, machineId, cancellationToken,
			() => ResetMachineCoreAsync(userId, machineId, cancellationToken));

	private async Task<object> ResetMachineCoreAsync(Guid userId, int machineId, CancellationToken cancellationToken)
	{
		var profile = await RequireProfileAsync(userId);
		await RequireMachineAsync(machineId);

		if (await HasRecoverableRoundAsync(userId, machineId))
			throw new InvalidOperationException("Cannot reset machine while an active round still exists");

		var session = await store.GetMachineSessionAsync(userId, machineId);
		if (session is null)
		{
			InvalidateCaches(userId, machineId);
			return new { success = true, message = "Machine session reset", walletBalance = profile.WalletBalance };
		}

		if (session.MachineCredits > 0m)
		{
			throw new InvalidOperationException("Cash out machine credits before resetting the machine");
		}

		await store.DeleteMachineSessionAsync(session.SessionId);
		InvalidateCaches(userId, machineId);

		return new { success = true, message = "Machine session reset", walletBalance = profile.WalletBalance };
	}

	private static JackpotInfoDto SnapshotJackpots(MachineLedgerState ledger) =>
		new(
			ledger.JackpotFullHouse,
			ledger.JackpotFullHouseRank,
			ledger.JackpotFourOfAKindA,
			ledger.JackpotFourOfAKindB,
			ledger.ActiveFourOfAKindSlot,
			ledger.JackpotStraightFlush,
			ledger.MachineSerial,
			ledger.MachineSerie,
			ledger.MachineKent,
			ledger.JackpotKent,
			ledger.KentStreak);

	private static string ResolveCabinetEventType(string commandType)
		=> NormalizeCabinetCommandType(commandType) switch
		{
			"cash_in" or "cash_out" => "credits_updated",
			"deal" or "repeat_deal" or "draw" or "take_score" => "round_updated",
			"double_up_start" or "double_up_guess" or "double_up_switch" or "swap_double_up_card" or "take_half" => "double_up_updated",
			"jackpot_rank_change" => "jackpot_updated",
			"join_machine" or "leave_machine" => "session_visibility_changed",
			"heartbeat" => "heartbeat_ack",
			"reconnect_sync" => "recovery_required",
			_ => "state_changed"
		};

	private static string ToDecimalString(decimal value)
		=> value.ToString("0.################", CultureInfo.InvariantCulture);

	private static string FirstNonEmpty(string primary, string fallback)
		=> string.IsNullOrWhiteSpace(primary) ? fallback : primary;

	private static string NormalizeCardRank(string rank, string? code)
	{
		var candidate = string.IsNullOrWhiteSpace(rank) && !string.IsNullOrWhiteSpace(code)
			? code![..^1]
			: rank;
		candidate = candidate.Trim().ToUpperInvariant();
		return candidate == "T" ? "10" : candidate;
	}

	private static string NormalizeCardSuit(string suit, string? code)
	{
		if (!string.IsNullOrWhiteSpace(code))
		{
			var fromCode = char.ToUpperInvariant(code![^1]);
			if ("HDCS".Contains(fromCode, StringComparison.Ordinal))
			{
				return fromCode.ToString();
			}
		}

		return suit.Trim().ToUpperInvariant() switch
		{
			"HEARTS" or "H" => "H",
			"DIAMONDS" or "D" => "D",
			"CLUBS" or "C" => "C",
			"SPADES" or "S" => "S",
			_ => "S"
		};
	}


	private static IReadOnlyList<PokerCardDto> BuildCardTrail(Lucky5DoubleUpSession session)
	{
		if (session.CurrentBoardCards is { Length: > 0 })
		{
			return session.CurrentBoardCards.Select(ToCleanRoomDto).ToArray();
		}
		return [ToCleanRoomDto(session.DealerCard)];
	}

	private static CleanRoomCard ConvertToCleanRoomCard(PokerCard c)
	{
		var rankInt = c.Rank switch
		{
			"A" => 14, "K" => 13, "Q" => 12, "J" => 11, "10" => 10,
			"9" => 9, "8" => 8, "7" => 7, "6" => 6, "5" => 5,
			"4" => 4, "3" => 3, "2" => 2,
			_ => throw new ArgumentException($"Unknown rank: {c.Rank}")
		};
		return new CleanRoomCard(rankInt, c.Suit[0]);
	}

	private static PokerCardDto ToDto(PokerCard c)
	{
		var cardId = ComputeCardId(c.Rank, c.Suit);
		var title = $"{c.Rank[0]}{c.Suit[0]}";
		return new PokerCardDto(cardId, title, c.Suit, c.Rank, c.Code);
	}

	private static PokerCardDto ToCleanRoomDto(CleanRoomCard c)
	{
		var rank = CleanRoomCard.GetLegacyRank(c.Rank);
		var suit = c.Suit.ToString();
		var cardId = ComputeCardId(rank, suit);
		var title = $"{rank[0]}{suit[0]}";
		return new PokerCardDto(cardId, title, suit, rank, $"{rank}{suit}");
	}

	private static int ComputeCardId(string rank, string suit)
	{
		// Map rank to 0-12 (2=0, ..., A=12)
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

		// Map both canonical names and CleanRoom short suits to base offsets.
		var suitOffset = suit switch
		{
			"H" or "Hearts" => 0,
			"D" or "Diamonds" => 13,
			"C" or "Clubs" => 26,
			"S" or "Spades" => 39,
			_ => 0
		};

		return suitOffset + rankIndex + 1; // CardId is 1-based
	}

	private void InvalidateCaches(Guid userId, int machineId)
	{
		stateCache.InvalidateActiveRound(userId, machineId);
		stateCache.InvalidateMachineSession(userId, machineId);
	}

	private static string MapHandCategory(HandEvaluation eval) => eval.Category switch
	{
		HandCategory.RoyalFlush => "RoyalFlush",
		HandCategory.StraightFlush => "StraightFlush",
		HandCategory.FourOfAKind => "FourOfAKind",
		HandCategory.FullHouse => "FullHouse",
		HandCategory.Flush => "Flush",
		HandCategory.Straight => "Straight",
		HandCategory.ThreeOfAKind => "ThreeOfAKind",
		HandCategory.TwoPair => "TwoPair",
		_ => "Nothing"
	};

	private async Task<Machine> RequireMachineAsync(int machineId)
	{
		var machine = await store.GetMachineAsync(machineId);
		if (machine is null || !machine.IsOpen)
			throw new KeyNotFoundException("Machine not found or closed");
		return machine;
	}

	private async Task<MachineLedgerState> RequireMachineLedgerAsync(int machineId)
	{
		return await store.GetOrInitializeMachineLedgerAsync(machineId);
	}

	private async Task<MemberProfile> RequireProfileAsync(Guid userId)
	{
		var profile = await store.GetProfileAsync(userId);
		if (profile is null) throw new KeyNotFoundException("Profile not found");
		return profile;
	}

	private static MachinePolicyState BuildMachinePolicyState(MachineLedgerState ledger)
	{
		return new MachinePolicyState
		{
			CreditsIn = ledger.CapitalIn,
			CreditsOut = ledger.CapitalOut,
			BaseCreditsOut = ledger.BaseCapitalOut,
			JackpotCreditsOut = ledger.JackpotCapitalOut,
			DoubleUpCreditsOut = ledger.DoubleUpCapitalOut,
			TargetRtp = ledger.TargetRtp,
			RoundCount = ledger.RoundCount,
			ConsecutiveLosses = ledger.ConsecutiveLosses,
			RoundsSinceMediumWin = ledger.RoundsSinceMediumWin,
			CooldownRoundsRemaining = ledger.CooldownRoundsRemaining,
			NetSinceLastClose = ledger.NetSinceLastClose,
			RoundsSinceLucky5Hit = ledger.RoundsSinceLucky5Hit
		};
	}
}
