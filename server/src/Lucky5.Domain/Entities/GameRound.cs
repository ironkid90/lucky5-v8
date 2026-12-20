namespace Lucky5.Domain.Entities;

using Lucky5.Domain.Game.CleanRoom;

public sealed class GameRound
{
    public Guid RoundId { get; init; } = Guid.NewGuid();
    public Guid UserId { get; init; }
    public int MachineId { get; init; }
    public string? RulesVersion { get; init; }
    public decimal? CloseThresholdAtDeal { get; init; }
    public int? VariantAtDeal { get; init; }
    public decimal BetAmount { get; set; }
    public List<PokerCard> InitialCards { get; set; } = new();
    public List<PokerCard> FinalCards { get; set; } = new();
    public string HandRank { get; set; } = "NoWin";
    public decimal WinAmount { get; set; }
    public decimal OriginalWinAmount { get; set; }
    public decimal JackpotWinAmount { get; set; }
    public decimal SettledAmount { get; set; }
    public bool IsPayoutSettled { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public decimal OutstandingAward => IsPayoutSettled
        ? 0m
        : DoubleUpSession?.CurrentAmount ?? Math.Max(WinAmount - SettledAmount, 0m);

    public bool IsCompleted { get; set; }
    public bool EnteredDoubleUp { get; set; }
    // Legacy writers read this flag as a whole-hand guard. Keep it set once a
    // split occurs or the board advances beyond step 0.
    public bool TakeHalfUsed { get; set; }
    public int? LastTakeHalfStep { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool TakeHalfUsedOnCurrentStep => LastTakeHalfStep is int step
        ? step == (DoubleUpSession?.CurrentRoundIndex ?? 0)
        : TakeHalfUsed;
    public PokerCard? DoubleUpCard { get; set; }
    public DistributionMode DistributionMode { get; set; } = DistributionMode.Neutral;
    public ulong RoundEntropySeed { get; set; }
    public int DrawAttempts { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;

    public FiveCardDrawState? CleanRoomState { get; set; }
    public Lucky5DoubleUpSession? DoubleUpSession { get; set; }
    public PolicyDistributionMode PolicyMode { get; set; } = PolicyDistributionMode.Neutral;
    public int ActiveFourOfAKindSlotAtDeal { get; set; }
    public bool DoubleUpOffered { get; set; } = true;
    public PokerCard? AceCard { get; set; }
    public int AceMultiplier { get; set; } = 1;
    public bool AceMultiplierFired { get; set; }
    public bool IsKent { get; set; }
    public int KentStreak { get; set; }
}
