namespace Lucky5.Domain.Game.CleanRoom;

using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

public sealed record RngProfileDescriptor(
    string VersionId,
    string Algorithm,
    string SeedDerivation,
    string ShuffleAlgorithm,
    int DeckSize,
    bool PlayerHistoryTuningAllowed,
    bool SyntheticNearMissAllowed)
{
    public static RngProfileDescriptor CleanRoomV1 { get; } = new(
        VersionId: "rng-splitmix64-sha256-v1",
        Algorithm: "SplitMix64 + unbiased rejection-sampling NextInt",
        SeedDerivation: "SHA-256 DeterministicSeed.Derive",
        ShuffleAlgorithm: "Fisher-Yates (standard 52-card deck)",
        DeckSize: 52,
        PlayerHistoryTuningAllowed: false,
        SyntheticNearMissAllowed: false);
}

public sealed record BonusRuleDescriptor(
    string VersionId,
    bool AceAutoWinsDoubleUp,
    bool LuckyFiveSwitchArmsNoLose,
    int LuckyFiveFirstSwitchMultiplier,
    int LuckyFiveRepeatSwitchMultiplier,
    int MaxSwitchesPerDoubleUpRound,
    int KentRequiredStreak,
    decimal JackpotFourOfAKindStart,
    decimal JackpotFourOfAKindCap,
    int JackpotFourOfAKindContribution,
    decimal JackpotFullHouseStart,
    decimal JackpotFullHouseRank14Cap,
    int JackpotFullHouseContribution,
    decimal JackpotStraightFlushStart,
    decimal JackpotStraightFlushCap,
    int JackpotStraightFlushContribution,
    decimal JackpotKentStart,
    decimal JackpotKentCap,
    int JackpotKentContribution)
{
    public static BonusRuleDescriptor LebaneseV1 { get; } = new(
        VersionId: "bonus-lebanese-v1",
        AceAutoWinsDoubleUp: true,
        LuckyFiveSwitchArmsNoLose: true,
        LuckyFiveFirstSwitchMultiplier: 4,
        LuckyFiveRepeatSwitchMultiplier: 2,
        MaxSwitchesPerDoubleUpRound: 2,
        KentRequiredStreak: 3,
        JackpotFourOfAKindStart: EngineConfig.Default.JackpotFourOfAKindStart,
        JackpotFourOfAKindCap: EngineConfig.Default.JackpotFourOfAKindCap,
        JackpotFourOfAKindContribution: EngineConfig.Default.JackpotFourOfAKindContribution,
        JackpotFullHouseStart: EngineConfig.Default.JackpotFullHouseStart,
        JackpotFullHouseRank14Cap: EngineConfig.Default.JackpotFullHouseRank14Cap,
        JackpotFullHouseContribution: EngineConfig.Default.JackpotFullHouseContribution,
        JackpotStraightFlushStart: EngineConfig.Default.JackpotStraightFlushStart,
        JackpotStraightFlushCap: EngineConfig.Default.JackpotStraightFlushCap,
        JackpotStraightFlushContribution: EngineConfig.Default.JackpotStraightFlushContribution,
        JackpotKentStart: EngineConfig.Default.JackpotKentStart,
        JackpotKentCap: EngineConfig.Default.JackpotKentCap,
        JackpotKentContribution: EngineConfig.Default.JackpotKentContribution);
}

public sealed record CabinetTierDescriptor(
    int MachineId,
    string Name,
    decimal MinBet,
    decimal MaxBet,
    decimal BetIncrement,
    decimal CloseThreshold,
    decimal DrawAnteMultiplier);

public sealed record ProfileGovernanceRecord(
    string ApprovedBy,
    DateTime ApprovedAtUtc,
    string AuditReason,
    string? RollbackFromVersion = null);

public sealed record ProfileGovernanceEvent(
    string Action,
    string TargetVersion,
    string? PreviousVersion,
    string Actor,
    DateTime OccurredAtUtc,
    string AuditReason,
    string ProfileSha256);

public sealed record VersionedMachineProfile(
    string ProfileId,
    string Version,
    RngProfileDescriptor Rng,
    string PaytableVersion,
    string PaytableName,
    IReadOnlyDictionary<string, int> PaytableMultipliers,
    BonusRuleDescriptor BonusRules,
    IReadOnlyList<CabinetTierDescriptor> Cabinets,
    decimal DisclosedBenchmarkTargetRtp,
    ProfileGovernanceRecord Governance,
    string ProfileSha256);

public static class MachineProfileRegistry
{
    private static readonly object Sync = new();
    private static readonly List<VersionedMachineProfile> Profiles = [];
    private static readonly List<ProfileGovernanceEvent> AuditEvents = [];
    private static VersionedMachineProfile _active;

    static MachineProfileRegistry()
    {
        var v1 = CreateFrozenProfile(
            profileId: "lucky5-lebanese-cabinet",
            version: "2026.12-v1",
            rng: RngProfileDescriptor.CleanRoomV1,
            paytableVersion: "paytable-lebanese-v1",
            paytable: PaytableProfile.Lebanese,
            bonusRules: BonusRuleDescriptor.LebaneseV1,
            cabinets:
            [
                new CabinetTierDescriptor(1, "Hamra 2.5K", 2_500m, 5_000m, 100m, 10_000_000m, 1.0m),
                new CabinetTierDescriptor(2, "Beirut 5K", 5_000m, 10_000m, 500m, 20_000_000m, 1.0m),
                new CabinetTierDescriptor(3, "VIP 10K", 10_000m, 20_000m, 1_000m, 40_000_000m, 1.0m)
            ],
            disclosedBenchmarkTargetRtp: 0.80m,
            governance: new ProfileGovernanceRecord(
                ApprovedBy: "system-baseline",
                ApprovedAtUtc: new DateTime(2026, 12, 22, 0, 0, 0, DateTimeKind.Utc),
                AuditReason: "Initial frozen CleanRoom Lebanese Lucky5 benchmark profile (fixed RNG/paytable, zero player-history tuning)."));

        Profiles.Add(v1);
        _active = v1;
        AuditEvents.Add(new ProfileGovernanceEvent(
            Action: "bootstrap",
            TargetVersion: v1.Version,
            PreviousVersion: null,
            Actor: v1.Governance.ApprovedBy,
            OccurredAtUtc: v1.Governance.ApprovedAtUtc,
            AuditReason: v1.Governance.AuditReason,
            ProfileSha256: v1.ProfileSha256));
    }

    public static VersionedMachineProfile Active
    {
        get { lock (Sync) return _active; }
    }

    public static IReadOnlyList<VersionedMachineProfile> ListAll()
    {
        lock (Sync) return Profiles.ToArray();
    }

    public static IReadOnlyList<ProfileGovernanceEvent> ListGovernanceAudit()
    {
        lock (Sync) return AuditEvents.ToArray();
    }

    public static VersionedMachineProfile? FindByVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return null;
        lock (Sync)
            return Profiles.LastOrDefault(p => string.Equals(p.Version, version.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static string ComputeCanonicalProfileHash(
        string profileId,
        string version,
        RngProfileDescriptor rng,
        string paytableVersion,
        string paytableName,
        IReadOnlyDictionary<string, int> multipliers,
        BonusRuleDescriptor bonusRules,
        IReadOnlyList<CabinetTierDescriptor> cabinets,
        decimal disclosedBenchmarkTargetRtp)
    {
        static string Fmt(decimal value) => value.ToString("0.0000", CultureInfo.InvariantCulture);

        var sortedMultipliers = multipliers
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        var normalizedCabinets = cabinets.Select(c => new
        {
            c.MachineId,
            c.Name,
            MinBet = Fmt(c.MinBet),
            MaxBet = Fmt(c.MaxBet),
            BetIncrement = Fmt(c.BetIncrement),
            CloseThreshold = Fmt(c.CloseThreshold),
            DrawAnteMultiplier = Fmt(c.DrawAnteMultiplier)
        }).ToArray();

        var canonical = JsonSerializer.Serialize(new
        {
            profileId,
            version,
            rng,
            paytableVersion,
            paytableName,
            multipliers = sortedMultipliers,
            bonusRules,
            cabinets = normalizedCabinets,
            disclosedBenchmarkTargetRtp = Fmt(disclosedBenchmarkTargetRtp)
        });
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static VersionedMachineProfile CreateFrozenProfile(
        string profileId,
        string version,
        RngProfileDescriptor rng,
        string paytableVersion,
        PaytableProfile paytable,
        BonusRuleDescriptor bonusRules,
        IReadOnlyList<CabinetTierDescriptor> cabinets,
        decimal disclosedBenchmarkTargetRtp,
        ProfileGovernanceRecord governance)
    {
        if (string.IsNullOrWhiteSpace(profileId)) throw new ArgumentException("Profile ID is required.", nameof(profileId));
        if (string.IsNullOrWhiteSpace(version)) throw new ArgumentException("Profile version is required.", nameof(version));
        if (rng.PlayerHistoryTuningAllowed || rng.SyntheticNearMissAllowed)
            throw new InvalidOperationException("Fixed disclosed RNG rules forbid player-history tuning and synthetic near-misses.");
        if (string.IsNullOrWhiteSpace(governance.ApprovedBy) || string.IsNullOrWhiteSpace(governance.AuditReason))
            throw new ArgumentException("Admin approval actor and audit reason are required.", nameof(governance));

        var frozenMultipliers = new ReadOnlyDictionary<string, int>(
            paytable.Payouts
                .OrderBy(kv => kv.Key.ToString(), StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key.ToString(), kv => kv.Value, StringComparer.Ordinal));

        var frozenCabinets = Array.AsReadOnly(cabinets.ToArray());
        var hash = ComputeCanonicalProfileHash(
            profileId, version, rng, paytableVersion, paytable.Name,
            frozenMultipliers, bonusRules, frozenCabinets, disclosedBenchmarkTargetRtp);

        return new VersionedMachineProfile(
            ProfileId: profileId,
            Version: version,
            Rng: rng,
            PaytableVersion: paytableVersion,
            PaytableName: paytable.Name,
            PaytableMultipliers: frozenMultipliers,
            BonusRules: bonusRules,
            Cabinets: frozenCabinets,
            DisclosedBenchmarkTargetRtp: disclosedBenchmarkTargetRtp,
            Governance: governance,
            ProfileSha256: hash);
    }

    public static VersionedMachineProfile ApproveAndActivate(VersionedMachineProfile candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (candidate.Rng.PlayerHistoryTuningAllowed || candidate.Rng.SyntheticNearMissAllowed)
            throw new InvalidOperationException("Cannot approve profile with player-history tuning or synthetic near-misses.");
        if (string.IsNullOrWhiteSpace(candidate.Governance.ApprovedBy) || string.IsNullOrWhiteSpace(candidate.Governance.AuditReason))
            throw new InvalidOperationException("Approval requires actor identity and non-empty audit reason.");

        var expectedHash = ComputeCanonicalProfileHash(
            candidate.ProfileId, candidate.Version, candidate.Rng, candidate.PaytableVersion, candidate.PaytableName,
            candidate.PaytableMultipliers, candidate.BonusRules, candidate.Cabinets, candidate.DisclosedBenchmarkTargetRtp);
        if (!string.Equals(candidate.ProfileSha256, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Profile SHA-256 digest does not match its canonical rules payload.");

        lock (Sync)
        {
            if (Profiles.Any(p => string.Equals(p.Version, candidate.Version, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Profile version '{candidate.Version}' already exists and is immutable.");

            var previousVersion = _active.Version;
            var frozen = candidate with
            {
                PaytableMultipliers = new ReadOnlyDictionary<string, int>(
                    new Dictionary<string, int>(candidate.PaytableMultipliers, StringComparer.Ordinal)),
                Cabinets = Array.AsReadOnly(candidate.Cabinets.ToArray())
            };
            Profiles.Add(frozen);
            _active = frozen;
            AuditEvents.Add(new ProfileGovernanceEvent(
                Action: "approve_activate",
                TargetVersion: frozen.Version,
                PreviousVersion: previousVersion,
                Actor: frozen.Governance.ApprovedBy.Trim(),
                OccurredAtUtc: frozen.Governance.ApprovedAtUtc,
                AuditReason: frozen.Governance.AuditReason.Trim(),
                ProfileSha256: frozen.ProfileSha256));
            return frozen;
        }
    }

    public static VersionedMachineProfile RollbackTo(string targetVersion, string adminActor, string auditReason)
    {
        if (string.IsNullOrWhiteSpace(targetVersion)) throw new ArgumentException("Target version is required.", nameof(targetVersion));
        if (string.IsNullOrWhiteSpace(adminActor)) throw new ArgumentException("Admin actor is required.", nameof(adminActor));
        if (string.IsNullOrWhiteSpace(auditReason)) throw new ArgumentException("Audit reason is required for rollback.", nameof(auditReason));

        lock (Sync)
        {
            var target = Profiles.FirstOrDefault(p => string.Equals(p.Version, targetVersion.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"Profile version '{targetVersion}' not found.");
            var previousVersion = _active.Version;
            var rolledAt = DateTime.UtcNow;
            var updated = target with
            {
                Governance = new ProfileGovernanceRecord(
                    ApprovedBy: adminActor.Trim(),
                    ApprovedAtUtc: rolledAt,
                    AuditReason: auditReason.Trim(),
                    RollbackFromVersion: previousVersion)
            };
            _active = updated;
            AuditEvents.Add(new ProfileGovernanceEvent(
                Action: "rollback",
                TargetVersion: updated.Version,
                PreviousVersion: previousVersion,
                Actor: adminActor.Trim(),
                OccurredAtUtc: rolledAt,
                AuditReason: auditReason.Trim(),
                ProfileSha256: updated.ProfileSha256));
            return updated;
        }
    }

    public static string ComputeReportSignature(string canonicalJson)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
}
