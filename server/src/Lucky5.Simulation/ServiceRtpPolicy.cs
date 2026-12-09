using Lucky5.Domain.Game.CleanRoom;

internal enum RtpStrategy
{
    Collect,
    Mixed,
    Ace,
    AceSplit,
    Aggressive,
    AggressiveSplit,
    Visible
}

internal readonly record struct VisibleBoard(
    CleanRoomCard Dealer, IReadOnlySet<CleanRoomCard> Seen, int Step, int Amount,
    int SwitchesRemaining, bool Protected, bool SplitAvailable, int Stake);

internal readonly record struct RtpMove(string? Guess = null, bool Split = false, bool Switch = false);

internal sealed class ServiceRtpPolicy(RtpStrategy strategy, ulong seed)
{
    private static readonly CleanRoomCard[] StandardDeck = FiveCardDrawEngine.BuildStandardDeck();
    private const int HypotheticalDraws = 32;
    public const int OpeningBoardGuesses = 4;

    public bool OpensBoard(int hand) => strategy switch
    {
        RtpStrategy.Collect => false,
        RtpStrategy.Mixed => Stream("mixed-50-50", hand).NextInt(2) == 1,
        _ => true
    };

    public int[] ChooseHolds(CleanRoomCard[] visible, int[] advice, int stake, int hand)
    {
        if (strategy != RtpStrategy.Visible) return advice;

        // All candidates use the same hypothetical replacements. Advice wins ties.
        int[][] masks = [advice, [0, 1, 2, 3, 4], [],
            advice.Concat(Enumerable.Range(0, 5).Where(slot => visible[slot].Rank == 14)).Distinct().ToArray()];
        var candidateMasks = masks.Select(mask => Enumerable.Range(0, 5).Select(mask.Contains).ToArray()).ToArray();
        var unseen = StandardDeck.Except(visible).ToArray();
        var random = Stream("visible-holds", hand);
        var scores = new long[masks.Length];
        var outcome = new CleanRoomCard[5];
        for (var sample = 0; sample < HypotheticalDraws; sample++)
        {
            for (var slot = 0; slot < 5; slot++)
            {
                var swap = slot + random.NextInt(unseen.Length - slot);
                (unseen[slot], unseen[swap]) = (unseen[swap], unseen[slot]);
            }
            for (var candidate = 0; candidate < masks.Length; candidate++)
            {
                var replacement = 0;
                for (var slot = 0; slot < 5; slot++)
                    outcome[slot] = candidateMasks[candidate][slot] ? visible[slot] : unseen[replacement++];
                scores[candidate] += FiveCardDrawEngine.ResolvePayout(FiveCardDrawEngine.EvaluateHand(outcome), stake);
            }
        }
        return masks[Array.IndexOf(scores, scores.Max())];
    }

    public RtpMove ChooseMove(VisibleBoard board, bool switchedAtStep)
    {
        var direction = board.Dealer.Rank == 14 || board.Dealer.Rank < 8 ? "Big" : "Small";
        return strategy switch
        {
            RtpStrategy.Mixed when board.Step == 0 => new(direction, Split: board.SplitAvailable),
            RtpStrategy.Ace or RtpStrategy.AceSplit when board.Step == 0 && board.Dealer.Rank == 14
                => new(direction, Split: strategy == RtpStrategy.AceSplit && board.SplitAvailable),
            RtpStrategy.Aggressive or RtpStrategy.AggressiveSplit when board.Step < OpeningBoardGuesses
                => new(direction, Split: strategy == RtpStrategy.AggressiveSplit && board.SplitAvailable),
            RtpStrategy.Visible when board.Step < OpeningBoardGuesses => ChooseVisibleMove(board, switchedAtStep),
            _ => default
        };
    }

    private static RtpMove ChooseVisibleMove(VisibleBoard board, bool switchedAtStep)
    {
        var possible = StandardDeck.Where(card => !board.Seen.Contains(card)).ToArray();
        var big = possible.Count(card => HypotheticalWin(board.Dealer, card, BigSmallGuess.Big));
        var small = possible.Count(card => HypotheticalWin(board.Dealer, card, BigSmallGuess.Small));
        var best = 1d * Math.Max(big, small) / possible.Length;
        if (!board.Protected && best < 0.57 && board.SwitchesRemaining > 0 && !switchedAtStep)
            return new(Switch: true);
        if (!board.Protected && best < 0.55) return default;
        return new(big >= small ? "Big" : "Small",
            Split: board.SplitAvailable && (best < 0.72 || board.Amount >= 8m * board.Stake));
    }

    internal static bool HypotheticalWin(CleanRoomCard dealer, CleanRoomCard challenger, BigSmallGuess guess)
        => dealer.Rank == 14 || challenger.Rank == 14 || challenger is { Rank: 5, Suit: 'S' }
            || (guess == BigSmallGuess.Big ? challenger.Rank > dealer.Rank : challenger.Rank < dealer.Rank);

    private SplitMix64Rng Stream(string purpose, int hand) => new(DeterministicSeed.Derive(seed, purpose, hand));
}
