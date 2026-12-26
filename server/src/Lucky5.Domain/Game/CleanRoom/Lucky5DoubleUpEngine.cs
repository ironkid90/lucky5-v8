namespace Lucky5.Domain.Game.CleanRoom;

/// <summary>
/// Classification of one double-up guess. <see cref="Tie"/> is a losing outcome in the live
/// resolver (equal ranks without an automatic win) and is reported separately for accounting.
/// </summary>
public enum DoubleUpGuessOutcome
{
	Win,
	Tie,
	Lose
}

/// <summary>
/// Exact remaining-deck counts for both Big and Small branches at a double-up decision point.
/// Counts include the dealer card and every visible or already revealed card in the exclusion set.
/// A card that wins both ways (challenger 5♠, or an Ace subject to the Ace safety rule) is counted
/// once in each winning branch and never in <see cref="TieCards"/>.
/// </summary>
public readonly record struct DoubleUpGuessProbability(
	int RemainingCards,
	int BigWinCards,
	int SmallWinCards,
	int TieCards)
{
	public int WinCards(BigSmallGuess guess) => guess switch
	{
		BigSmallGuess.Big => BigWinCards,
		BigSmallGuess.Small => SmallWinCards,
		_ => throw new ArgumentOutOfRangeException(nameof(guess), guess, "Unsupported double-up guess.")
	};

	public int LossCards(BigSmallGuess guess) => RemainingCards - WinCards(guess) - TieCards;

	public double WinProbability(BigSmallGuess guess)
		=> RemainingCards == 0 ? 0d : (double)WinCards(guess) / RemainingCards;

	public double TieProbability
		=> RemainingCards == 0 ? 0d : (double)TieCards / RemainingCards;
}

public static class Lucky5DoubleUpEngine
{
	public static Lucky5DoubleUpSession Start(
		int openingAmount,
		ulong seedRoot,
		int machineCreditBaseline = 0,
		Lucky5DoubleUpOptions? options = null,
		int boardBetAmount = 0,
		int? closeThreshold = null)
	{
		var defaultThreshold = closeThreshold ?? Decimal.ToInt32(EngineConfig.Default.CloseThreshold);
		var resolvedOptions = options ?? new Lucky5DoubleUpOptions(MaxCreditLimit: defaultThreshold);
		var deck = FiveCardDrawEngine.ShuffleDeck(seedRoot, "double-up");
		return CreateSessionFromDeck(seedRoot, deck, openingAmount, machineCreditBaseline, resolvedOptions, boardBetAmount, closeThreshold);
	}

	public static Lucky5DoubleUpSession CreateSessionFromDeck(
		ulong seedRoot,
		IEnumerable<CleanRoomCard> deck,
		int openingAmount,
		int machineCreditBaseline = 0,
		Lucky5DoubleUpOptions? options = null,
		int boardBetAmount = 0,
		int? closeThreshold = null,
		DoubleUpSteeringProfile? steering = null)
	{
		if (openingAmount <= 0)
		{
			throw new ArgumentOutOfRangeException(nameof(openingAmount), openingAmount, "Opening amount must be positive.");
		}

		var defaultThreshold = closeThreshold ?? Decimal.ToInt32(EngineConfig.Default.CloseThreshold);
		var resolvedOptions = options ?? new Lucky5DoubleUpOptions(MaxCreditLimit: defaultThreshold);
		var deckArray = deck.ToArray();
		if (deckArray.Length < 2)
		{
			throw new ArgumentException("Double-up deck must contain at least two cards.", nameof(deck));
		}

		var roundSeed = DeterministicSeed.Derive(seedRoot, "double-up-round", 0);
		var session = new Lucky5DoubleUpSession(
			SeedRoot: seedRoot,
			RoundSeedToken: roundSeed,
			Deck: deckArray,
			DealerIndex: 0,
			DealerCard: deckArray[0],
			CurrentAmount: openingAmount,
			MachineCreditBaseline: machineCreditBaseline,
			CurrentRoundIndex: 0,
			SwitchCountInRound: 0,
			LuckyHitCount: 0,
			// Lucky 5 no-lose mode only arms when 5S is found via an explicit SWITCH.
			// The opening dealer card and a high/low challenger reveal must not activate it.
			IsNoLoseActive: false,
			Options: resolvedOptions,
			PlayedDealerIndexes: Array.Empty<int>(),
			CurrentBoardCards: [deckArray[0]],
			CurrentBoardComplete: false,
			BoardHandRank: null,
			LastBoardBonusAmount: 0,
			BoardBonusTotal: 0,
			LastResolvedBoardSlotIndex: 1,
			BetAmount: boardBetAmount,
			Steering: steering);

		return session;
	}

	public static Lucky5DoubleUpSession SwitchDealer(Lucky5DoubleUpSession session)
	{
		EnsurePlayable(session);
		session = RefreshBoardSessionIfNeeded(session);

		if (session.SwitchCountInRound >= session.Options.MaxSwitchesPerRound)
		{
			throw new InvalidOperationException("Maximum switch count reached for this double-up round.");
		}

		var nextDealerIndex = session.DealerIndex + 1;
		if (nextDealerIndex >= session.Deck.Length - 1)
		{
			throw new InvalidOperationException("No more cards available to switch the dealer.");
		}

		var dealerCard = session.Deck[nextDealerIndex];
		var isLuckyFive = dealerCard.Rank == 5 && dealerCard.Suit == 'S';
		var luckyHitCount = isLuckyFive ? session.LuckyHitCount + 1 : session.LuckyHitCount;
		var multiplier = isLuckyFive
			? session.LuckyHitCount == 0
				? session.Options.FirstLuckyMultiplier
				: session.Options.RepeatLuckyMultiplier
			: 1;
		var board = PrepareBoardForReveal(session);
		if (board.Length == 0)
		{
			board = [dealerCard];
		}
		else
		{
			board[^1] = dealerCard;
		}

		var switchedSession = session with
		{
			DealerIndex = nextDealerIndex,
			DealerCard = dealerCard,
			CurrentAmount = checked(session.CurrentAmount * multiplier),
			SwitchCountInRound = session.SwitchCountInRound + 1,
			LuckyHitCount = luckyHitCount,
			IsNoLoseActive = session.IsNoLoseActive || (isLuckyFive && session.Options.LuckyFiveArmsNoLose),
			CurrentBoardCards = board,
			CurrentBoardComplete = false,
			BoardHandRank = null,
			LastBoardBonusAmount = 0,
			LastResolvedBoardSlotIndex = Math.Min(board.Length, 5)
		};

		return switchedSession;
	}

	public static Lucky5DoubleUpSession SwapChallenger(Lucky5DoubleUpSession session, int swapPosition)
	{
		EnsurePlayable(session);
		session = RefreshBoardSessionIfNeeded(session);

		if (swapPosition < 0 || swapPosition >= session.Deck.Length)
		{
			throw new InvalidOperationException("Invalid swap position.");
		}

		if (swapPosition <= session.DealerIndex)
		{
			throw new InvalidOperationException("Cannot swap to a card at or before the dealer position.");
		}

		var challengerCard = session.Deck[swapPosition];
		var swappedSession = session with
		{
			SwapActivePosition = swapPosition
		};

		return swappedSession;
	}

	public static Lucky5DoubleUpResolution ResolveGuess(Lucky5DoubleUpSession session, BigSmallGuess guess)
	    {
	        EnsurePlayable(session);
	        session = RefreshBoardSessionIfNeeded(session);

	        var challengerIndex = session.SwapActivePosition >= 0
	            ? session.SwapActivePosition
	            : session.DealerIndex + 1;
		if (challengerIndex >= session.Deck.Length)
		{
			// Deck exhausted — force a loss by treating the last card as the challenger
			// (player cannot win when dealer is the only card left)
			challengerIndex = session.DealerIndex;
		}

		if (session.Steering is not null
			&& session.DealerIndex + 1 < session.Deck.Length
			&& challengerIndex < session.Deck.Length)
		{
			var steered = ApplyDoubleUpSteering(session, guess, challengerIndex);
			if (steered.Deck is not null)
			{
				session = session with { Deck = steered.Deck };
				challengerIndex = steered.ChallengerIndex;
			}
		}

		var challengerCard = session.Deck[challengerIndex];
		var previousAmount = session.CurrentAmount;
		var playerWins = IsWinningGuess(session.DealerCard, challengerCard, guess, session.Options);
		var boardBeforeReveal = PrepareBoardForReveal(session);
		var boardAfterReveal = boardBeforeReveal
			.Concat([challengerCard])
			.ToArray();
		var resolvedSlotIndex = Math.Min(boardAfterReveal.Length, 5);

		if (playerWins)
		{
			var (boardHandRank, boardBonusAmount) = ResolveBoardBonus(session, boardAfterReveal);
			var nextAmount = checked(previousAmount * 2 + boardBonusAmount);
			var continuedSession = session with
			{
				DealerIndex = challengerIndex,
				DealerCard = challengerCard,
				CurrentAmount = nextAmount,
				CurrentRoundIndex = session.CurrentRoundIndex + 1,
				SwitchCountInRound = 0,
				LuckyHitCount = 0,
				IsNoLoseActive = session.IsNoLoseActive,
				SwapActivePosition = -1,
				PlayedDealerIndexes = AppendPlayedDealerIndex(session),
				CurrentBoardCards = boardAfterReveal,
				CurrentBoardComplete = boardAfterReveal.Length >= 5,
				BoardHandRank = boardHandRank,
				LastBoardBonusAmount = boardBonusAmount,
				BoardBonusTotal = checked(session.BoardBonusTotal + boardBonusAmount),
				LastResolvedBoardSlotIndex = resolvedSlotIndex
			};

			var shouldCloseMachine = session.MachineCreditBaseline < session.Options.MaxCreditLimit
				&& session.MachineCreditBaseline + nextAmount >= session.Options.MaxCreditLimit;

			var resultSession = shouldCloseMachine
				? continuedSession with
				{
					IsTerminal = true,
					TerminalOutcome = Lucky5DoubleUpOutcome.MachineClosed,
					CashoutCredits = nextAmount
				}
				: continuedSession;

			var outcome = shouldCloseMachine
				? Lucky5DoubleUpOutcome.MachineClosed
				: Lucky5DoubleUpOutcome.Win;

			return new Lucky5DoubleUpResolution(
				guess,
				session.DealerCard,
				challengerCard,
				outcome,
				previousAmount,
				resultSession.CurrentAmount,
				resultSession.CashoutCredits,
				resultSession);
		}

		if (session.IsNoLoseActive)
		{
			var safeSession = session with
			{
				DealerIndex = challengerIndex,
				DealerCard = challengerCard,
				CurrentRoundIndex = session.CurrentRoundIndex + 1,
				SwitchCountInRound = 0,
				LuckyHitCount = 0,
				IsNoLoseActive = false,
				IsTerminal = true,
				TerminalOutcome = Lucky5DoubleUpOutcome.SafeFail,
				CashoutCredits = previousAmount,
				PlayedDealerIndexes = AppendPlayedDealerIndex(session),
				CurrentBoardCards = boardAfterReveal,
				CurrentBoardComplete = boardAfterReveal.Length >= 5,
				BoardHandRank = null,
				LastBoardBonusAmount = 0,
				LastResolvedBoardSlotIndex = resolvedSlotIndex
			};

			return new Lucky5DoubleUpResolution(
				guess,
				session.DealerCard,
				challengerCard,
				Lucky5DoubleUpOutcome.SafeFail,
				previousAmount,
				previousAmount,
				previousAmount,
				safeSession);
		}

		var loseSession = session with
		{
			DealerIndex = challengerIndex,
			DealerCard = challengerCard,
			CurrentAmount = 0,
			CurrentRoundIndex = session.CurrentRoundIndex + 1,
			SwitchCountInRound = 0,
			LuckyHitCount = 0,
			IsNoLoseActive = false,
			IsTerminal = true,
			TerminalOutcome = Lucky5DoubleUpOutcome.Lose,
			CashoutCredits = 0,
			PlayedDealerIndexes = AppendPlayedDealerIndex(session),
			CurrentBoardCards = boardAfterReveal,
			CurrentBoardComplete = boardAfterReveal.Length >= 5,
			BoardHandRank = null,
			LastBoardBonusAmount = 0,
			LastResolvedBoardSlotIndex = resolvedSlotIndex
		};

		return new Lucky5DoubleUpResolution(
			guess,
			session.DealerCard,
			challengerCard,
			Lucky5DoubleUpOutcome.Lose,
			previousAmount,
			0,
			0,
			loseSession);
	}

	/// <summary>
	/// Classifies one guess under the same predicate as <see cref="ResolveGuess"/>.
	/// A tie (equal ranks with no automatic win) resolves as a loss in live play.
	/// </summary>
	public static DoubleUpGuessOutcome ClassifyGuess(
		CleanRoomCard dealerCard,
		CleanRoomCard challengerCard,
		BigSmallGuess guess,
		Lucky5DoubleUpOptions? options = null)
	{
		var resolvedOptions = options ?? new Lucky5DoubleUpOptions();
		if (IsWinningGuess(dealerCard, challengerCard, guess, resolvedOptions))
		{
			return DoubleUpGuessOutcome.Win;
		}

		return challengerCard.Rank == dealerCard.Rank
			? DoubleUpGuessOutcome.Tie
			: DoubleUpGuessOutcome.Lose;
	}

	/// <summary>
	/// Returns exact remaining-deck outcome counts for Big and Small from the supplied visible
	/// cards. Pass every revealed card (including the current dealer) in <paramref name="visibleCards"/>;
	/// the dealer is added automatically. Unrevealed deck composition is never inspected.
	/// </summary>
	public static DoubleUpGuessProbability MeasureGuessProbabilities(
		CleanRoomCard dealerCard,
		IEnumerable<CleanRoomCard>? visibleCards = null,
		Lucky5DoubleUpOptions? options = null)
	{
		var resolvedOptions = options ?? new Lucky5DoubleUpOptions();
		var excluded = new HashSet<CleanRoomCard>();
		if (visibleCards is not null)
		{
			foreach (var card in visibleCards)
			{
				excluded.Add(card);
			}
		}

		excluded.Add(dealerCard);
		return MeasureRemainingDeckProbabilities(
			dealerCard,
			FiveCardDrawEngine.BuildStandardDeck().Where(card => !excluded.Contains(card)),
			resolvedOptions);
	}

	/// <summary>
	/// Returns exact outcome counts for an explicit multiset of cards that can still be drawn.
	/// The caller supplies the remaining cards (excluding every already revealed card) and must
	/// preserve duplicates: a production pressure deck may contain repeated or removed cards.
	/// The dealer card must not be silently removed from this multiset; a duplicate dealer-rank
	/// card is a legitimate remaining challenger and counts as a tie unless an automatic win applies.
	/// </summary>
	public static DoubleUpGuessProbability MeasureRemainingDeckProbabilities(
		CleanRoomCard dealerCard,
		IEnumerable<CleanRoomCard> remainingCards,
		Lucky5DoubleUpOptions? options = null)
	{
		ArgumentNullException.ThrowIfNull(remainingCards);
		var resolvedOptions = options ?? new Lucky5DoubleUpOptions();
		var remaining = 0;
		var bigWins = 0;
		var smallWins = 0;
		var ties = 0;
		foreach (var challenger in remainingCards)
		{
			remaining++;
			var bigWin = IsWinningGuess(dealerCard, challenger, BigSmallGuess.Big, resolvedOptions);
			var smallWin = IsWinningGuess(dealerCard, challenger, BigSmallGuess.Small, resolvedOptions);
			if (bigWin) bigWins++;
			if (smallWin) smallWins++;
			if (!bigWin && !smallWin) ties++;
		}

		return new DoubleUpGuessProbability(remaining, bigWins, smallWins, ties);
	}

	private static bool IsWinningGuess(
		CleanRoomCard dealerCard,
		CleanRoomCard challengerCard,
		BigSmallGuess guess,
		Lucky5DoubleUpOptions options)
	{
		if (challengerCard.Rank == 5 && challengerCard.Suit == 'S')
		{
			return true;
		}

		if (options.AceCountsHiOrLo && challengerCard.Rank == 14)
		{
			return true;
		}

		if (options.AceCountsHiOrLo && dealerCard.Rank == 14)
		{
			return true;
		}

		return guess switch
		{
			BigSmallGuess.Big => challengerCard.Rank > dealerCard.Rank,
			BigSmallGuess.Small => challengerCard.Rank < dealerCard.Rank,
			_ => throw new ArgumentOutOfRangeException(nameof(guess), guess, "Unsupported double-up guess.")
		};
	}

	private static (CleanRoomCard[]? Deck, int ChallengerIndex) ApplyDoubleUpSteering(
		Lucky5DoubleUpSession session, BigSmallGuess guess, int targetIndex)
	{
		if (session.Steering is not { } steering)
		{
			return (null, targetIndex);
		}

		// A chosen swap position is steered too, so it cannot bypass the bucket.
		var first = Math.Max(session.DealerIndex + 1, targetIndex);
		if (first >= session.Deck.Length) return (null, targetIndex);

		var forceWin = steering.ShouldForceWin(session.CurrentRoundIndex);
		var nearMiss = steering.ShouldNearMiss(session.CurrentRoundIndex);
		var trap = !forceWin && steering.ShouldPreferTrapCard(session.CurrentRoundIndex);
		var matches = new List<int>();
		var nearMatches = new List<int>();
		var trapMatches = new List<int>();
		for (var index = first; index < session.Deck.Length; index++)
		{
			var card = session.Deck[index];
			var wins = IsWinningGuess(session.DealerCard, card, guess, session.Options);
			if (wins != forceWin) continue;
			matches.Add(index);
			if (trap && card.Rank is 2 or 13) trapMatches.Add(index);
			if (nearMiss && IsNearMissCard(session.DealerCard, card, wins)) nearMatches.Add(index);
		}

		var candidates = trap && trapMatches.Count > 0 ? trapMatches
			: nearMatches.Count > 0 ? nearMatches
			: matches;
		if (candidates.Count == 0) return (null, first);

		var rng = new SplitMix64Rng(DeterministicSeed.Derive(
			session.RoundSeedToken, "double-up-steering-pick", session.CurrentRoundIndex));
		var chosen = candidates[rng.NextInt(candidates.Count)];
		var deck = (CleanRoomCard[])session.Deck.Clone();
		(deck[first], deck[chosen]) = (deck[chosen], deck[first]);
		return (deck, first);
	}

	private static bool IsNearMissCard(CleanRoomCard dealer, CleanRoomCard challenger, bool wins)
	{
		// Automatic-win cards are not near misses.
		if (challenger is { Rank: 5, Suit: 'S' } || challenger.Rank == 14) return false;
		if (dealer.Rank == 14) return false;
		if (!wins && challenger.Rank == dealer.Rank) return true; // tie: heartbreak loss
		return Math.Abs(challenger.Rank - dealer.Rank) == 1;
	}

	private static int[] AppendPlayedDealerIndex(Lucky5DoubleUpSession session)
	{
		var source = session.PlayedDealerIndexes ?? Array.Empty<int>();
		var result = new int[source.Length + 1];
		Array.Copy(source, result, source.Length);
		result[^1] = session.DealerIndex;
		return result;
	}

	private static CleanRoomCard[] PrepareBoardForReveal(Lucky5DoubleUpSession session)
	{
		if (session.CurrentBoardComplete)
		{
			return [session.DealerCard];
		}

		if (session.CurrentBoardCards is { Length: > 0 })
		{
			return session.CurrentBoardCards.ToArray();
		}

		return [session.DealerCard];
	}

	private static Lucky5DoubleUpSession RefreshBoardSessionIfNeeded(Lucky5DoubleUpSession session)
	{
		if (!session.CurrentBoardComplete && session.DealerIndex < session.Deck.Length - 1)
		{
			return session;
		}

		var nextRoundSeed = DeterministicSeed.Derive(session.SeedRoot, "double-up-round", session.CurrentRoundIndex + 1);
		var continuationDeck = BuildContinuationDeck(session.DealerCard, nextRoundSeed);
		return session with
		{
			RoundSeedToken = nextRoundSeed,
			Deck = continuationDeck,
			DealerIndex = 0,
			SwapActivePosition = -1,
			CurrentBoardCards = [session.DealerCard],
			CurrentBoardComplete = false,
			BoardHandRank = null,
			LastBoardBonusAmount = 0,
			LastResolvedBoardSlotIndex = 1
		};
	}

	private static CleanRoomCard[] BuildContinuationDeck(CleanRoomCard dealerCard, ulong roundSeed)
	{
		var deckTail = FiveCardDrawEngine.ShuffleDeck(
			roundSeed,
			"double-up-continuation",
			FiveCardDrawEngine.BuildStandardDeck().Where(card => card != dealerCard));
		return [dealerCard, .. deckTail];
	}

	private static (HandCategory? HandRank, int BonusAmount) ResolveBoardBonus(
		Lucky5DoubleUpSession session,
		IReadOnlyList<CleanRoomCard> boardCards)
	{
		if (boardCards.Count != 5 || session.BetAmount <= 0)
		{
			return (null, 0);
		}

		var evaluation = FiveCardDrawEngine.EvaluateHand(boardCards);
		var bonusAmount = FiveCardDrawEngine.ResolvePayout(evaluation, session.BetAmount, PaytableProfile.TwoPairMinimum);
		if (bonusAmount <= 0)
		{
			return (evaluation.Category, 0);
		}

		return (evaluation.Category, bonusAmount);
	}

	private static void EnsurePlayable(Lucky5DoubleUpSession session)
	{
		ArgumentNullException.ThrowIfNull(session);

		if (session.IsTerminal)
		{
			throw new InvalidOperationException("Double-up session is already terminal.");
		}
	}
}
