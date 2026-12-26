namespace Lucky5.Domain.Game.CleanRoom;

public enum PolicyDistributionMode
{
    Cold = 0,
    Neutral = 1,
    Hot = 2
}

public enum PayoutTier
{
    Small = 0,
    Medium = 1,
    Big = 2
}

public sealed class MachinePolicyState
{
    public decimal CreditsIn { get; set; }
    public decimal CreditsOut { get; set; }
    public decimal BaseCreditsOut { get; set; }
    public decimal JackpotCreditsOut { get; set; }
    public decimal DoubleUpCreditsOut { get; set; }
    public decimal TargetRtp { get; set; } = EngineConfig.Default.TargetRtp;
    public int RoundCount { get; set; }

    public int ConsecutiveLosses { get; set; }
    public int RoundsSinceMediumWin { get; set; }
    public int CooldownRoundsRemaining { get; set; }

    public decimal NetSinceLastClose { get; set; }
    public int RoundsSinceLucky5Hit { get; set; }

    public decimal ObservedRtp => CreditsIn <= 0m ? TargetRtp : decimal.Round(CreditsOut / CreditsIn, 4);
    public decimal BaseRtp => CreditsIn <= 0m ? 0.3200m : decimal.Round(BaseCreditsOut / CreditsIn, 4);
    public decimal JackpotRtp => CreditsIn <= 0m ? 0m : decimal.Round(JackpotCreditsOut / CreditsIn, 4);
    public decimal DoubleUpRtp => CreditsIn <= 0m ? 0m : decimal.Round(DoubleUpCreditsOut / CreditsIn, 4);
    public decimal Drift => ObservedRtp - TargetRtp;

    public decimal ComputeSmoothedObservedRtp(EngineConfig? config = null)
    {
        var cfg = config ?? EngineConfig.Default;
        var window = Math.Max(1, cfg.RtpSmoothingWindow);
        var rounds = Math.Max(0, RoundCount);

        if (rounds <= 0 || CreditsIn <= 0m)
        {
            return TargetRtp;
        }

        var minSamples = Math.Max(1, cfg.RtpMinSamplesForControl);
        if (rounds < minSamples)
        {
            return TargetRtp;
        }

        var windowAfterWarmup = Math.Max(1, window - minSamples + 1);
        var blend = Math.Min(1m, (rounds - minSamples + 1m) / (decimal)windowAfterWarmup);

        return decimal.Round((ObservedRtp * blend) + (TargetRtp * (1m - blend)), 4);
    }

    public decimal ComputeSmoothedDrift(EngineConfig? config = null)
    {
        var cfg = config ?? EngineConfig.Default;
        var smoothedObserved = ComputeSmoothedObservedRtp(cfg);
        var raw = smoothedObserved - TargetRtp;
        return Math.Clamp(raw, -cfg.MaxDriftClamp, cfg.MaxDriftClamp);
    }
}

public readonly record struct PayoutScaleResult(
    decimal SmallScale,
    decimal MediumScale,
    decimal BigScale)
{
    public decimal ForTier(PayoutTier tier) => tier switch
    {
        PayoutTier.Small => SmallScale,
        PayoutTier.Medium => MediumScale,
        PayoutTier.Big => BigScale,
        _ => SmallScale
    };
}

public static class MachinePolicy
{
    private static readonly CleanRoomCard FiveOfSpades = new(5, 'S');
    private static readonly int[] HighValueRanks = [14, 13, 12, 11];

    // All tuning constants now come from EngineConfig; these are convenience accessors for the default.
    // Backing field + setter pattern. The simulator and any code that needs to
    // override the default config (calibration sweeps, per-machine policy) can
    // assign Cfg. Most call sites just read Cfg.X and don't care about mutation.
    private static EngineConfig _cfg = EngineConfig.Default;
    public static EngineConfig Cfg
    {
        get => _cfg;
        set => _cfg = value;
    }

    public static decimal CloseThreshold => Cfg.CloseThreshold;

    public static PayoutTier ClassifyHand(HandCategory category) => category switch
    {
        HandCategory.TwoPair => PayoutTier.Small,
        HandCategory.ThreeOfAKind => PayoutTier.Small,
        HandCategory.Straight => PayoutTier.Medium,
        HandCategory.Flush => PayoutTier.Medium,
        HandCategory.FullHouse => PayoutTier.Medium,
        HandCategory.FourOfAKind => PayoutTier.Big,
        HandCategory.StraightFlush => PayoutTier.Big,
        HandCategory.RoyalFlush => PayoutTier.Big,
        _ => PayoutTier.Small
    };

    public static bool IsSoftCapActive(decimal netSinceLastClose) => netSinceLastClose >= Cfg.SoftCapHard;
    public static bool IsSoftCapWarning(decimal netSinceLastClose) => netSinceLastClose >= Cfg.SoftCapWarning;

    // ---------- Distribution Mode ----------

    public static PolicyDistributionMode ResolveDistributionMode(
        MachinePolicyState state,
        ulong entropySeed,
        EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;

        if (state.NetSinceLastClose >= cfg.CloseThreshold)
            return PolicyDistributionMode.Hot;

        if (state.NetSinceLastClose >= cfg.SoftCapHard)
            return PolicyDistributionMode.Hot;

        if (state.ConsecutiveLosses >= cfg.StreakHardThreshold + 5)
            return PolicyDistributionMode.Hot;

        if (state.CooldownRoundsRemaining > 0
            && state.ConsecutiveLosses < cfg.StreakSoftThreshold
            && state.NetSinceLastClose < cfg.CloseThreshold)
            return PolicyDistributionMode.Neutral;

        var drift = state.ComputeSmoothedDrift(cfg);
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "policy-mode"));
        var noise = (decimal)((rng.NextUnit() - 0.5) * (double)(cfg.JitterAmplitude * 2m));
        var adjustedDrift = drift + noise;

        var streakBoost = ComputeStreakBoost(state, cfg);
        adjustedDrift -= streakBoost;

        if (state.RoundsSinceLucky5Hit >= 40)
            adjustedDrift -= 0.05m;
        else if (state.RoundsSinceLucky5Hit >= 20)
            adjustedDrift -= 0.02m;

        if (state.NetSinceLastClose >= cfg.SoftCapWarning)
        {
            var capPressure = (state.NetSinceLastClose - cfg.SoftCapWarning) / (cfg.SoftCapHard - cfg.SoftCapWarning);
            adjustedDrift -= capPressure * 0.08m;
        }

        if (adjustedDrift > cfg.DeadZone)
            return PolicyDistributionMode.Cold;

        if (adjustedDrift < -cfg.DeadZone)
            return PolicyDistributionMode.Hot;

        return PolicyDistributionMode.Neutral;
    }

    // ---------- Payout Scale (symmetric controller, no fun-pressure) ----------

    public static PayoutScaleResult ResolvePayoutScale(
        MachinePolicyState state,
        ulong entropySeed,
        EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "payout-scale"));
        var jitter = (decimal)((rng.NextUnit() - 0.5) * (double)cfg.JitterAmplitude);

        var liveScale = ResolveLivePayoutScale(state, jitter, cfg);

        // Warmup: controller is inactive for first 30 rounds (no correction),
        // but we do NOT artificially boost payouts. The live scale at baseline
        // is used directly — no generosity burst that machine-hoppers can exploit.
        return liveScale;
    }

    private static PayoutScaleResult ResolveLivePayoutScale(MachinePolicyState state, decimal jitter, EngineConfig cfg)
    {
        var observedBaseRtp = Math.Max(state.BaseRtp, cfg.MinimumObservedBaseRtp);
        var targetBaseRtp = ComputeTargetBaseRtp(state, cfg);
        var equilibriumScale = targetBaseRtp / observedBaseRtp;
        var rampFactor = cfg.ConvergenceHorizon <= 0
            ? 1m
            : Math.Min(1m, state.RoundCount / (decimal)cfg.ConvergenceHorizon);
        var drift = state.ComputeSmoothedDrift(cfg);

        decimal correction;
        if (Math.Abs(drift) <= cfg.DeadZone)
        {
            correction = 0m;
        }
        else
        {
            correction = Math.Clamp(-drift * cfg.CorrectionGain * rampFactor, -cfg.MaxCorrection, cfg.MaxCorrection);
        }

        var rawScale = equilibriumScale + correction + jitter;
        var smallScale = rawScale * cfg.SmallTierFactor;
        var mediumScale = rawScale * cfg.MediumTierFactor;
        var bigScale = rawScale * cfg.BigTierFactor;

        // Warmup: blend each tier's opening scale down to equilibrium.
        // At RoundCount=1, the opening scales are used exactly (progress=0).
        // At RoundCount=WarmupRounds, the equilibrium scales are used (progress=1).
        if (state.RoundCount > 0 && state.RoundCount <= cfg.WarmupRounds)
        {
            var warmupProgress = cfg.WarmupRounds <= 1
                ? 1m
                : (state.RoundCount - 1m) / (cfg.WarmupRounds - 1m);
            smallScale = Lerp(cfg.WarmupOpeningSmallScale, smallScale, warmupProgress);
            mediumScale = Lerp(cfg.WarmupOpeningMediumScale, mediumScale, warmupProgress);
            bigScale = Lerp(cfg.WarmupOpeningBigScale, bigScale, warmupProgress);
        }

        return new PayoutScaleResult(
            Math.Clamp(smallScale, cfg.MinPayoutScale, cfg.MaxPayoutScale),
            Math.Clamp(mediumScale, cfg.MinPayoutScale, cfg.MaxPayoutScale),
            Math.Clamp(bigScale, cfg.MinPayoutScale, cfg.MaxPayoutScale));
    }

    public static decimal ResolvePayoutScaleFlat(MachinePolicyState state, ulong entropySeed, EngineConfig? config = null)
    {
        var tiered = ResolvePayoutScale(state, entropySeed, config);
        return tiered.SmallScale;
    }

    // ---------- Unified Policy Entry Point ----------

    /// <summary>
    /// Unified policy resolution that returns telemetry alongside the effective scale.
    /// This replaces the piecemeal ResolvePayoutScale calls over time.
    /// </summary>
    public static MachinePolicyResolution ResolvePolicy(MachinePolicyState state, ulong entropySeed, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var distributionMode = ResolveDistributionMode(state, entropySeed, cfg);
        var payoutScale = ResolvePayoutScale(state, entropySeed, cfg);
        
        // Compute individual adjustment components for telemetry
        var baseScale = ComputeBaseScale(state, cfg);
        var correctionGainAdjustment = ComputeCorrectionGainAdjustment(state, cfg);
        var warmupBias = ComputeWarmupBias(state, cfg);
        var pityBoost = ComputePityBoost(state, cfg);
        var jackpotLeakAdjustment = ComputeJackpotLeakAdjustment(state, cfg);
        var doubleUpLeakAdjustment = ComputeDoubleUpLeakAdjustment(state, cfg);
        
        var effectiveScale = payoutScale.SmallScale; // Base effective scale
        var envelopeMode = ResolveEnvelopeMode(state, distributionMode, cfg);
        
        var isWarmupActive = state.RoundCount < cfg.WarmupRounds;
        var isPityActive = pityBoost > 0m;
        var isCrisisActive = state.ConsecutiveLosses >= cfg.CrisisThreshold;
        
        var telemetry = new MachinePolicyTelemetry(
            IsWarmupActive: isWarmupActive,
            IsPityActive: isPityActive,
            IsCrisisActive: isCrisisActive,
            BaseScale: baseScale,
            WarmupBias: warmupBias,
            PityBoost: pityBoost,
            JackpotLeakAdjustment: jackpotLeakAdjustment,
            DoubleUpLeakAdjustment: doubleUpLeakAdjustment,
            EffectiveScale: effectiveScale,
            EnvelopeMode: envelopeMode,
            RoundCount: state.RoundCount,
            ConsecutiveLosses: state.ConsecutiveLosses,
            RoundsSinceMediumWin: state.RoundsSinceMediumWin,
            ObservedRtp: state.ObservedRtp,
            TargetRtp: state.TargetRtp);
        
        return new MachinePolicyResolution(
            EffectiveScale: effectiveScale,
            DistributionMode: distributionMode,
            EnvelopeMode: envelopeMode,
            Telemetry: telemetry);
    }

    private static decimal ComputeBaseScale(MachinePolicyState state, EngineConfig cfg)
    {
        var observedBaseRtp = Math.Max(state.BaseRtp, cfg.MinimumObservedBaseRtp);
        var targetBaseRtp = ComputeTargetBaseRtp(state, cfg);
        return targetBaseRtp / observedBaseRtp;
    }

    private static decimal ComputeTargetBaseRtp(MachinePolicyState state, EngineConfig cfg)
    {
        var targetRtp = state.TargetRtp == 0m ? cfg.TargetRtp : state.TargetRtp;
        // Smart accountant: once the machine has a representative history,
        // budget base payouts from what this machine actually pays on jackpots
        // and double-up. A collect-only player therefore leaves the base game
        // the whole remaining budget instead of a static double-up reserve.
        var minSamples = Math.Max(1, cfg.RtpMinSamplesForControl);
        var window = Math.Max(minSamples, cfg.RtpSmoothingWindow);
        var blend = state.RoundCount < minSamples || state.CreditsIn <= 0m
            ? 0m
            : window <= minSamples
                ? 1m
                : Math.Clamp((state.RoundCount - minSamples + 1m) / (window - minSamples + 1m), 0m, 1m);
        var observedJackpotRtp = state.CreditsIn > 0m ? state.JackpotRtp : cfg.TargetJackpotRtp;
        var observedDoubleUpRtp = state.CreditsIn > 0m ? state.DoubleUpRtp : cfg.TargetDoubleUpRtp;
        var effectiveJackpotRtp = cfg.TargetJackpotRtp + ((observedJackpotRtp - cfg.TargetJackpotRtp) * blend);
        var effectiveDoubleUpRtp = cfg.TargetDoubleUpRtp + ((observedDoubleUpRtp - cfg.TargetDoubleUpRtp) * blend);
        return Math.Max(0.02m, targetRtp - effectiveDoubleUpRtp - effectiveJackpotRtp);
    }

    private static decimal ComputeCorrectionGainAdjustment(MachinePolicyState state, EngineConfig cfg)
    {
        var drift = state.ComputeSmoothedDrift(cfg);
        var rampFactor = cfg.ConvergenceHorizon <= 0
            ? 1m
            : Math.Min(1m, state.RoundCount / (decimal)cfg.ConvergenceHorizon);
        
        if (Math.Abs(drift) <= cfg.DeadZone)
            return 0m;
        
        return Math.Clamp(-drift * cfg.CorrectionGain * rampFactor, -cfg.MaxCorrection, cfg.MaxCorrection);
    }

    private static decimal ComputeWarmupBias(MachinePolicyState state, EngineConfig cfg)
    {
        if (state.RoundCount <= 0 || state.RoundCount > cfg.WarmupRounds)
            return 0m;
        
        var decay = cfg.WarmupRounds <= 1
            ? 0m
            : 1m - ((state.RoundCount - 1m) / (cfg.WarmupRounds - 1m));
        return Math.Max(0m, decay) * 0.08m;
    }

    private static decimal ComputePityBoost(MachinePolicyState state, EngineConfig cfg)
    {
        // Continuous sigmoid pity — no discrete tiers that create predictable relief waves.
        // sigmoid((losses - 6) / 3) ramps smoothly: ~0 at 0 losses, ~0.5 at 6 losses, ~0.88 at 12 losses.
        var x = (double)(state.ConsecutiveLosses - 6) / 3.0;
        var sigmoid = 1.0 / (1.0 + Math.Exp(-x));
        var boost = (decimal)(sigmoid * 0.14); // max ~0.12 at 12+ losses

        // Drought bonus (smooth, not discrete)
        if (state.RoundsSinceMediumWin >= cfg.MediumWinDroughtThreshold)
            boost += 0.02m;

        return Math.Min(boost, cfg.PityBoostCap);
    }

    private static decimal ComputeJackpotLeakAdjustment(MachinePolicyState state, EngineConfig cfg)
    {
        // Apply jackpot RTP cap as a negative adjustment
        if (state.JackpotRtp > cfg.JackpotRtpSoftCap)
        {
            var excess = state.JackpotRtp - cfg.JackpotRtpSoftCap;
            return -excess * cfg.JackpotLeakDamp;
        }
        return 0m;
    }

    private static decimal ComputeDoubleUpLeakAdjustment(MachinePolicyState state, EngineConfig cfg)
    {
        // Apply double-up RTP cap as a negative adjustment
        if (state.DoubleUpRtp > cfg.DoubleUpRtpHardCap)
        {
            var excess = state.DoubleUpRtp - cfg.DoubleUpRtpHardCap;
            return -excess * 0.5m; // Simple damping factor
        }
        return 0m;
    }

    private static PolicyEnvelopeMode ResolveEnvelopeMode(MachinePolicyState state, PolicyDistributionMode distributionMode, EngineConfig cfg)
    {
        if (state.RoundCount < cfg.WarmupRounds)
            return PolicyEnvelopeMode.Recovery;
        
        if (state.CooldownRoundsRemaining > 0)
            return PolicyEnvelopeMode.Cooldown;
        
        if (state.NetSinceLastClose >= cfg.SoftCapHard)
            return PolicyEnvelopeMode.Pressure;
        
        return distributionMode switch
        {
            PolicyDistributionMode.Cold => PolicyEnvelopeMode.Pressure,
            PolicyDistributionMode.Hot => PolicyEnvelopeMode.Recovery,
            _ => PolicyEnvelopeMode.Neutral
        };
    }

    /// <summary>
    /// Double-up is a cabinet rule, not a balancing lever. RTP control must happen through
    /// base-game scaling and double-up deck pressure while keeping this feature available.
    /// </summary>
    public static bool ShouldOfferDoubleUp(MachinePolicyState state, ulong entropySeed, EngineConfig? config = null)
        => true;

    // ---------- Cooldown ----------

    public static int ComputeCooldownLength(HandCategory winCategory, ulong entropySeed, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "cooldown-jitter"));

        // Weighted random cooldown: prevents the "every win = 2 quiet rounds" pattern.
        // Distribution: 1r=20%, 2r=35%, 3r=25%, 4r=15%, 5r=5%
        var roll = rng.NextUnit();
        var weightedCooldown = roll switch
        {
            < 0.20 => 1,
            < 0.55 => 2,
            < 0.80 => 3,
            < 0.95 => 4,
            _ => 5
        };

        // Big wins get +1 cooldown
        if (winCategory is HandCategory.FourOfAKind or HandCategory.StraightFlush or HandCategory.RoyalFlush)
            weightedCooldown += 1;

        return Math.Max(weightedCooldown, 1);
    }

    // Overload for simulation compatibility (no entropy seed)
    public static int ComputeCooldownLength(HandCategory winCategory, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        return winCategory switch
        {
            HandCategory.FourOfAKind or HandCategory.StraightFlush or HandCategory.RoyalFlush => cfg.CooldownLength + 1,
            HandCategory.FullHouse or HandCategory.Flush or HandCategory.Straight => cfg.CooldownLength,
            _ => Math.Max(cfg.CooldownLength - 1, 1)
        };
    }

    // ---------- Double-Up Deck Pressure ----------

    public static CleanRoomCard[] BuildDoubleUpDeck(
        CleanRoomCard[] standardDeck,
        ulong entropySeed,
        int roundsSinceLucky5Hit,
        decimal netSinceLastClose,
        PolicyDistributionMode roundPolicyMode)
    {
        return BuildDoubleUpDeck(
            standardDeck,
            entropySeed,
            roundsSinceLucky5Hit,
            netSinceLastClose,
            roundPolicyMode,
            state: null,
            openingAmount: 0,
            machineCreditBaseline: 0);
    }

    public static CleanRoomCard[] BuildDoubleUpDeck(
        CleanRoomCard[] standardDeck,
        ulong entropySeed,
        int roundsSinceLucky5Hit,
        decimal netSinceLastClose,
        PolicyDistributionMode roundPolicyMode,
        MachinePolicyState? state,
        int openingAmount,
        int machineCreditBaseline,
        EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var resolved = ResolveDoubleUpPressure(
            entropySeed, roundsSinceLucky5Hit, netSinceLastClose, roundPolicyMode,
            state, openingAmount, machineCreditBaseline, cfg);
        var pressure = resolved.Pressure;
        var rng = resolved.Rng;

        if (Math.Abs(pressure) < 0.12m)
        {
            return standardDeck;
        }

        return pressure > 0m
            ? BuildPressureDoubleUpDeck(standardDeck, pressure, roundsSinceLucky5Hit, rng, cfg)
            : BuildRecoveryDoubleUpDeck(standardDeck, -pressure, roundsSinceLucky5Hit, rng, cfg);
    }

    private static (decimal Pressure, SplitMix64Rng Rng) ResolveDoubleUpPressure(
        ulong entropySeed,
        int roundsSinceLucky5Hit,
        decimal netSinceLastClose,
        PolicyDistributionMode roundPolicyMode,
        MachinePolicyState? state,
        int openingAmount,
        int machineCreditBaseline,
        EngineConfig cfg)
    {
        var pressure = ComputeDoubleUpDeckPressure(
            state, roundsSinceLucky5Hit, netSinceLastClose, roundPolicyMode,
            openingAmount, machineCreditBaseline, cfg);
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "double-up-deck-pressure"));

        // Deck anomaly: 15% chance per DU session to invert pressure.
        // Creates surprise outcomes — sometimes the machine helps the player,
        // sometimes it burns them when they expected it to be easy.
        if (rng.NextUnit() < 0.15)
        {
            pressure = -pressure;
        }

        return (pressure, rng);
    }

    /// <summary>
    /// Selects the hidden live double-up bucket from the same effective pressure
    /// used by the deck builder. The bucket sets the desired win rate and
    /// near-miss frequency for the chain; it is not part of the public snapshot.
    /// </summary>
    public static DoubleUpSteeringProfile? BuildDoubleUpSteeringProfile(
        ulong entropySeed,
        int roundsSinceLucky5Hit,
        decimal netSinceLastClose,
        PolicyDistributionMode roundPolicyMode,
        MachinePolicyState? state,
        int openingAmount,
        int machineCreditBaseline,
        EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var settings = cfg.ResolvedDoubleUpBuckets;
        if (!settings.Enabled) return null;

        var resolved = ResolveDoubleUpPressure(
            entropySeed, roundsSinceLucky5Hit, netSinceLastClose, roundPolicyMode,
            state, openingAmount, machineCreditBaseline, cfg);
        var pressure = resolved.Pressure;
        var bucket = pressure >= settings.DrainThreshold ? DoubleUpBucket.Drain
            : pressure >= settings.ColdThreshold ? DoubleUpBucket.Cold
            : pressure <= settings.HotThreshold ? DoubleUpBucket.Hot
            : pressure <= settings.WarmThreshold ? DoubleUpBucket.Warm
            : DoubleUpBucket.Neutral;

        // Bucket jitter: an adjacent bucket is chosen part of the time so the
        // cabinet cannot be predicted from its displayed credit state alone.
        var jitterRng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "double-up-bucket-jitter"));
        var jitterRoll = jitterRng.NextInt(10_000);
        if (jitterRoll < Math.Clamp(settings.BucketJitterBasisPoints, 0, 10_000))
        {
            var direction = jitterRng.NextInt(2) == 0 ? -1 : 1;
            bucket = (DoubleUpBucket)Math.Clamp((int)bucket + direction, (int)DoubleUpBucket.Hot, (int)DoubleUpBucket.Drain);
        }

        var winBasisPoints = bucket switch
        {
            DoubleUpBucket.Drain => settings.DrainWinBasisPoints,
            DoubleUpBucket.Cold => settings.ColdWinBasisPoints,
            DoubleUpBucket.Warm => settings.WarmWinBasisPoints,
            DoubleUpBucket.Hot => settings.HotWinBasisPoints,
            _ => settings.NeutralWinBasisPoints
        };

        // Smart accountant: once the machine has enough play history, target
        // the actual machine-level RTP gap rather than a static bucket table.
        // A machine that paid too little becomes more generous; one that paid
        // too much tightens and arms traps earlier and harder.
        var trapAfterWins = Math.Max(0, settings.TrapAfterWins);
        var trapPenalty = Math.Clamp(settings.TrapPenaltyBasisPoints, 0, 10_000);
        var trapMaxPenalty = Math.Clamp(settings.TrapMaxPenaltyBasisPoints, 0, 10_000);
        var trapCard = Math.Clamp(settings.TrapCardBasisPoints, 0, 10_000);
        var trapActivation = Math.Clamp(settings.TrapActivationBasisPoints, 0, 10_000);
        if (state is not null && state.RoundCount >= Math.Max(1, cfg.RtpMinSamplesForControl) && state.CreditsIn > 0m)
        {
            var targetRtp = state.TargetRtp > 0m ? state.TargetRtp : cfg.TargetRtp;
            var smoothedRtp = state.ComputeSmoothedObservedRtp(cfg);
            var rtpGap = targetRtp - smoothedRtp; // positive: machine under-paid
            var overpaid = smoothedRtp - targetRtp;
            winBasisPoints += (int)Math.Round(rtpGap * settings.RtpResponsivenessBasisPoints);

            var timingShift = (int)Math.Round(overpaid * settings.TrapTimingBasisPoints);
            trapAfterWins = Math.Clamp(
                settings.TrapAfterWins - timingShift,
                settings.MinTrapAfterWins,
                Math.Max(settings.MinTrapAfterWins, settings.MaxTrapAfterWins));
            var penaltyShift = (int)Math.Round(overpaid * settings.TrapPenaltyResponsivenessBasisPoints);
            trapPenalty = Math.Clamp(settings.TrapPenaltyBasisPoints + penaltyShift, 0, 10_000);
            trapMaxPenalty = Math.Clamp(settings.TrapMaxPenaltyBasisPoints + penaltyShift * 2, 0, 10_000);
            // When under target the trap becomes less likely to arm; when over
            // target it becomes nearly certain.
            trapActivation = Math.Clamp(
                settings.TrapActivationBasisPoints + (int)Math.Round(overpaid * 10_000m), 0, 10_000);
        }

        // Per-session noise makes the hidden profile less predictable without
        // changing the long-run accountant correction.
        var noiseRange = Math.Clamp(settings.WinRateNoiseBasisPoints, 0, 5_000);
        if (noiseRange > 0)
        {
            var noiseRng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "double-up-accountant-noise"));
            winBasisPoints += noiseRng.NextInt(noiseRange * 2 + 1) - noiseRange;
        }

        return new DoubleUpSteeringProfile(
            bucket,
            Math.Clamp(winBasisPoints, settings.MinimumWinBasisPoints, settings.MaximumWinBasisPoints),
            Math.Clamp(settings.NearMissBasisPoints, 0, 10_000),
            entropySeed,
            trapAfterWins,
            trapPenalty,
            trapMaxPenalty,
            trapCard,
            trapActivation);
    }

    public static CleanRoomCard[] BuildDoubleUpPlayDeck(
            CleanRoomCard[] standardDeck,
            ulong entropySeed,
            int roundsSinceLucky5Hit,
            decimal netSinceLastClose,
            PolicyDistributionMode roundPolicyMode,
            MachinePolicyState? state,
            int openingAmount,
            int machineCreditBaseline,
            EngineConfig? config = null)
        {
            var cfg = config ?? Cfg;
            var pressureDeck = BuildDoubleUpDeck(
                standardDeck,
                entropySeed,
                roundsSinceLucky5Hit,
                netSinceLastClose,
                roundPolicyMode,
                state,
                openingAmount,
                machineCreditBaseline,
                cfg);

            // Keep extra 5♠ copies in the live double-up deck for Lucky-5 moments.
            var settings = cfg.ResolvedDoubleUpBuckets;
            var targetFives = Math.Clamp(1 + settings.ExtraFiveSpades, 1, 4);
            var fiveSpades = pressureDeck.Count(card => card.Rank == 5 && card.Suit == 'S');
            if (fiveSpades < targetFives)
            {
                var augmented = pressureDeck.ToList();
                while (fiveSpades < targetFives)
                {
                    augmented.Add(FiveOfSpades);
                    fiveSpades++;
                }
                pressureDeck = augmented.ToArray();
            }

            // The live layer uses bucket steering plus the resulting shuffled deck;
            // fixed-profile benchmark paths call CreateSessionFromDeck without Steering.
            return FiveCardDrawEngine.ShuffleDeck(entropySeed, "double-up", pressureDeck);
        }

    public static decimal ComputeDoubleUpDeckPressure(
        MachinePolicyState? state,
        int roundsSinceLucky5Hit,
        decimal netSinceLastClose,
        PolicyDistributionMode roundPolicyMode,
        int openingAmount,
        int machineCreditBaseline,
        EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        decimal pressure = roundPolicyMode switch
        {
            PolicyDistributionMode.Cold => 0.22m,
            PolicyDistributionMode.Hot => -0.16m,
            _ => 0m
        };

        if (state is not null)
        {
            if (state.RoundCount >= cfg.DoubleUpPressureMinRounds)
            {
                var drift = state.ComputeSmoothedDrift(cfg);
                if (Math.Abs(drift) > cfg.DoubleUpPressureSoftDrift)
                {
                    pressure += (drift / Math.Max(cfg.MaxDriftClamp, 0.0001m)) * 0.52m;
                }

                var doubleUpExcess = state.DoubleUpRtp - cfg.TargetDoubleUpRtp;
                pressure += (doubleUpExcess / Math.Max(cfg.TargetDoubleUpRtp, 0.0001m)) * 0.38m;
            }

            // Pity relief REMOVED from DU deck pressure.
            // Pity now only affects base-game payout scale (single-channel).
            // The DU deck remains neutral during loss streaks — the player's only
            // enemy is the cards themselves, not a ratcheting difficulty system.
        }

        if (cfg.CloseThreshold > 0m && machineCreditBaseline > 0 && openingAmount > 0)
        {
            var projectedWin = machineCreditBaseline + (openingAmount * 2m);
            var closeCallStart = cfg.CloseThreshold * cfg.DoubleUpCloseCallPressureStart;
            if (projectedWin >= closeCallStart)
            {
                var closePressure = (projectedWin - closeCallStart) / Math.Max(cfg.CloseThreshold - closeCallStart, 1m);
                pressure += Math.Clamp(closePressure, 0m, 1m) * 0.24m;
            }
        }

        if (roundsSinceLucky5Hit >= cfg.DoubleUpPressureRecoveryDroughtRounds)
        {
            pressure -= 0.18m;
        }

        if (netSinceLastClose >= cfg.SoftCapHard)
        {
            pressure += 0.18m;
        }

        return Math.Clamp(pressure, -1m, 1m);
    }

    private static CleanRoomCard[] BuildPressureDoubleUpDeck(
        CleanRoomCard[] standardDeck,
        decimal pressure,
        int roundsSinceLucky5Hit,
        SplitMix64Rng rng,
        EngineConfig cfg)
    {
        var deck = new List<CleanRoomCard>(standardDeck);

        // Phase 1: Remove auto-win cards (aces, 5♠) based on pressure.
        // This is the base lever — fewer auto-wins = harder DU.
        var maxBudget = Math.Clamp((int)Math.Ceiling(pressure * cfg.DoubleUpPressureMaxKeyRemovals), 1, cfg.DoubleUpPressureMaxKeyRemovals);
        var randomizedMax = Math.Max(maxBudget / 2, rng.NextInt(maxBudget + 1));
        var removalBudget = randomizedMax;
        var removals = 0;

        // Remove aces first (auto-win cards)
        removals += RemoveMatching(deck, card => card.Rank == 14, removalBudget - removals, rng, cfg);

        // Remove 5♠ under high pressure
        if (roundsSinceLucky5Hit < cfg.DoubleUpPressureRecoveryDroughtRounds && pressure >= 0.42m && removals < removalBudget)
        {
            removals += RemoveMatching(deck, card => card.Rank == FiveOfSpades.Rank && card.Suit == FiveOfSpades.Suit, 1, rng, cfg);
        }

        // Phase 2: ADD duplicate middle ranks to create close calls.
        // This is the "lam3a" engine — the reason every DU round feels tense.
        // More 7s, 8s, 9s = more coin-flip situations where BIG/SMALL is ambiguous.
        // More duplicate ranks = more TIES (house wins) = the worst feeling.
        if (pressure >= 0.20m)
        {
            // Add 2-4 duplicate middle cards to create ambiguity
            var closeCallRanks = new[] { 7, 8, 9, 6, 10 };
            var addCount = pressure >= 0.60m ? 4 : (pressure >= 0.40m ? 3 : 2);

            for (int i = 0; i < addCount && deck.Count < 56; i++) // Cap at 56 to avoid infinite growth
            {
                var rank = closeCallRanks[rng.NextInt(closeCallRanks.Length)];
                var suit = "CDHS"[rng.NextInt(4)];
                var card = new CleanRoomCard(rank, suit);
                // Only add if this exact card isn't already duplicated excessively
                if (deck.Count(c => c.Rank == rank) < 6)
                {
                    deck.Add(card);
                }
            }
        }

        // Phase 3: Under extreme pressure, remove some edge cards too
        if (pressure >= 0.58m && removals < removalBudget)
        {
            removals += RemoveMatching(deck, card => card.Rank is 2 or 13, removalBudget - removals, rng, cfg);
        }

        if (pressure >= 0.74m && removals < removalBudget)
        {
            removals += RemoveMatching(deck, card => card.Rank is 3 or 12, removalBudget - removals, rng, cfg);
        }

        return deck.ToArray();
    }

    private static CleanRoomCard[] BuildPressureSequenceDeck(CleanRoomCard[] deck, decimal pressure, ulong entropySeed, EngineConfig cfg)
    {
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "double-up-sequence-pressure"));
        var groups = deck
            .GroupBy(card => card.Rank)
            .Select(group =>
            {
                var cards = group.ToList();
                rng.Shuffle(cards);
                return cards;
            })
            .ToList();
            
        rng.Shuffle(groups);

        if (pressure < cfg.DoubleUpSequencePressureStart)
        {
            var middleGroups = groups
                .Where(group => group[0].Rank is >= 6 and <= 10)
                .ToList();
            // middleGroups are already shuffled via rng.Shuffle(groups), but we can shuffle cards
            var middleCards = middleGroups.SelectMany(g => g).ToList();
            rng.Shuffle(middleCards);
            
            var edgeGroups = groups
                .Where(group => group[0].Rank is < 6 or > 10)
                .ToList();
            var edgeCards = edgeGroups.SelectMany(g => g).ToList();
            rng.Shuffle(edgeCards);
            
            return middleCards.Concat(edgeCards).ToArray();
        }

        return groups.SelectMany(group => group).ToArray();
    }

    private static bool ShouldReleaseLowExposureDoubleUp(ulong entropySeed, EngineConfig cfg)
    {
        if (cfg.DoubleUpSuspenseReleaseChance <= 0m)
        {
            return false;
        }

        if (cfg.DoubleUpSuspenseReleaseChance >= 1m)
        {
            return true;
        }

        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "double-up-suspense-release"));
        return (decimal)rng.NextUnit() < cfg.DoubleUpSuspenseReleaseChance;
    }

    private static CleanRoomCard[] BuildRecoveryDoubleUpDeck(
        CleanRoomCard[] standardDeck,
        decimal recovery,
        int roundsSinceLucky5Hit,
        SplitMix64Rng rng,
        EngineConfig cfg)
    {
        var deck = new List<CleanRoomCard>(standardDeck);
        if (roundsSinceLucky5Hit < cfg.DoubleUpPressureRecoveryDroughtRounds && recovery < 0.40m)
        {
            return deck.ToArray();
        }

        // Recovery mode: make DU exciting with more 5♠ appearances.
        // 5♠ is the "lam3a" card — it arms no-lose mode and multiplies.
        // Appears ~30% of recovery sessions (not every time — keeps it surprising).
        // Players may switch AWAY from 5♠ hoping for a better BIG/SMALL card.
        if (rng.NextUnit() < 0.30)
        {
            // Add 1-2 extra 5♠ to the deck (player might see it on switch)
            var extraSpades = recovery >= 0.65m ? 2 : 1;
            for (int i = 0; i < extraSpades && deck.Count(c => c.Rank == 5 && c.Suit == 'S') < 4; i++)
            {
                deck.Add(new CleanRoomCard(5, 'S'));
            }
        }

        // Add 1-2 high cards for decisive BIG/SMALL moments
        if (recovery >= 0.30m)
        {
            var highRank = rng.NextInt(2) == 0 ? 14 : 13;
            var highSuit = "CDHS"[rng.NextInt(4)];
            deck.Add(new CleanRoomCard(highRank, highSuit));
        }

        // 40% chance: add a trap card even during hot streaks
        // Keeps tension — you never know if the next card is safe
        if (rng.NextUnit() < 0.40)
        {
            var trapRank = 6 + rng.NextInt(5); // 6-10
            var trapSuit = "CDHS"[rng.NextInt(4)];
            deck.Add(new CleanRoomCard(trapRank, trapSuit));
        }

        return deck.ToArray();
    }

    private static int RemoveMatching(
        List<CleanRoomCard> deck,
        Func<CleanRoomCard, bool> predicate,
        int maxRemovals,
        SplitMix64Rng rng,
        EngineConfig cfg)
    {
        var removed = 0;
        while (removed < maxRemovals && deck.Count > cfg.DoubleUpMinDeckSize)
        {
            var candidates = deck
                .Select((card, index) => new { card, index })
                .Where(candidate => predicate(candidate.card))
                .Select(candidate => candidate.index)
                .ToArray();

            if (candidates.Length == 0)
            {
                break;
            }

            var removeIndex = candidates[rng.NextInt(candidates.Length)];
            deck.RemoveAt(removeIndex);
            removed++;
        }

        return removed;
    }

    // ---------- Streak Boost ----------

    private static decimal ComputeStreakBoost(MachinePolicyState state, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        decimal boost = 0m;

        if (state.ConsecutiveLosses >= cfg.StreakHardThreshold)
        {
            boost += 0.06m;
        }
        else if (state.ConsecutiveLosses >= cfg.StreakSoftThreshold)
        {
            var progress = (decimal)(state.ConsecutiveLosses - cfg.StreakSoftThreshold) / (cfg.StreakHardThreshold - cfg.StreakSoftThreshold);
            boost += 0.02m + progress * 0.04m;
        }

        if (state.RoundsSinceMediumWin >= cfg.MediumWinDroughtThreshold)
        {
            boost += 0.02m;
        }

        return boost;
    }

    private static decimal Lerp(decimal start, decimal end, decimal amount)
        => start + ((end - start) * Math.Clamp(amount, 0m, 1m));

    // ---------- Deck Alteration (bounded: ±2 cards) ----------

    public static CleanRoomCard[] AlterDeck(
        CleanRoomCard[] standardDeck,
        PolicyDistributionMode mode,
        ulong entropySeed,
        int consecutiveLosses = 0,
        EngineConfig? config = null)
    {
        if (mode == PolicyDistributionMode.Neutral)
            return standardDeck;

        var cfg = config ?? Cfg;
        var rng = new SplitMix64Rng(DeterministicSeed.Derive(entropySeed, "policy-alter"));

        if (mode == PolicyDistributionMode.Cold)
            return AlterDeckCold(standardDeck, rng, cfg);

        return AlterDeckHot(standardDeck, rng, consecutiveLosses, cfg);
    }

    private static CleanRoomCard[] AlterDeckCold(CleanRoomCard[] deck, SplitMix64Rng rng, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var altered = new List<CleanRoomCard>(deck.Length);
        var removals = 0;

        foreach (var card in deck)
        {
            if (removals >= cfg.MaxColdRemovals)
            {
                altered.Add(card);
                continue;
            }

            // Never remove 5♠
            if (cfg.NeverRemoveFiveOfSpades && card.Rank == FiveOfSpades.Rank && card.Suit == FiveOfSpades.Suit)
            {
                altered.Add(card);
                continue;
            }

            if (Array.IndexOf(HighValueRanks, card.Rank) >= 0 && rng.NextUnit() < 0.30)
            {
                removals++;
                continue;
            }

            altered.Add(card);
        }

        if (altered.Count < cfg.MinDeckSize)
            return deck;

        return altered.ToArray();
    }

    private static CleanRoomCard[] AlterDeckHot(CleanRoomCard[] deck, SplitMix64Rng rng, int consecutiveLosses, EngineConfig? config = null)
    {
        var cfg = config ?? Cfg;
        var altered = new List<CleanRoomCard>(deck);
        var additions = 0;

        // First addition: 5♠ (pity-timer gated)
        if (consecutiveLosses >= cfg.StreakSoftThreshold && rng.NextUnit() < 0.40 && additions < cfg.MaxHotAdditions)
        {
            altered.Add(FiveOfSpades);
            additions++;
        }

        // Second addition: one high card
        if (consecutiveLosses >= cfg.StreakHardThreshold && rng.NextUnit() < 0.25 && additions < cfg.MaxHotAdditions)
        {
            var rank = HighValueRanks[rng.NextInt(HighValueRanks.Length)];
            char suit = "SHDC"[rng.NextInt(4)];
            altered.Add(new CleanRoomCard(rank, suit));
            additions++;
        }

        return altered.ToArray();
    }
}
