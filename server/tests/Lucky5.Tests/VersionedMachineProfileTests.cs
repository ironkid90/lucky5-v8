namespace Lucky5.Tests;

using Lucky5.Domain.Game.CleanRoom;
using Xunit;

public class VersionedMachineProfileTests
{
    [Fact]
    public void ActiveProfileHasImmutableHashAndForbidsPlayerTuningOrSyntheticNearMisses()
    {
        var active = MachineProfileRegistry.Active;
        Assert.False(string.IsNullOrWhiteSpace(active.Version));
        Assert.Equal(64, active.ProfileSha256.Length);
        Assert.False(active.Rng.PlayerHistoryTuningAllowed);
        Assert.False(active.Rng.SyntheticNearMissAllowed);
        Assert.Equal(52, active.Rng.DeckSize);
        Assert.Equal(3, active.Cabinets.Count);
    }

    [Fact]
    public void CreatingProfileWithPlayerHistoryTuningOrNearMissThrows()
    {
        var badRng = RngProfileDescriptor.CleanRoomV1 with { PlayerHistoryTuningAllowed = true };
        Assert.Throws<InvalidOperationException>(() => MachineProfileRegistry.CreateFrozenProfile(
            "bad-profile", "test-v1", badRng, "paytable-v1", PaytableProfile.Lebanese,
            BonusRuleDescriptor.LebaneseV1, MachineProfileRegistry.Active.Cabinets, 0.80m,
            new ProfileGovernanceRecord("admin", DateTime.UtcNow, "invalid test")));

        var badNearMiss = RngProfileDescriptor.CleanRoomV1 with { SyntheticNearMissAllowed = true };
        Assert.Throws<InvalidOperationException>(() => MachineProfileRegistry.CreateFrozenProfile(
            "bad-profile-2", "test-v2", badNearMiss, "paytable-v1", PaytableProfile.Lebanese,
            BonusRuleDescriptor.LebaneseV1, MachineProfileRegistry.Active.Cabinets, 0.80m,
            new ProfileGovernanceRecord("admin", DateTime.UtcNow, "invalid test")));
    }

    [Fact]
    public void VersionedProfileSupportsAdminApprovalAndRollbackWithAuditReason()
    {
        var baseline = MachineProfileRegistry.Active;
        var candidateVersion = $"2026.12-test-{Guid.NewGuid():N}"[..24];
        var candidate = MachineProfileRegistry.CreateFrozenProfile(
            baseline.ProfileId,
            candidateVersion,
            RngProfileDescriptor.CleanRoomV1,
            baseline.PaytableVersion,
            PaytableProfile.Lebanese,
            BonusRuleDescriptor.LebaneseV1,
            baseline.Cabinets,
            0.80m,
            new ProfileGovernanceRecord("qa-admin", DateTime.UtcNow, "Verified candidate profile"));

        try
        {
            var activated = MachineProfileRegistry.ApproveAndActivate(candidate);
            Assert.Equal(candidateVersion, MachineProfileRegistry.Active.Version);
            Assert.Equal(candidate.ProfileSha256, activated.ProfileSha256);

            // Immutability: re-approving the same version must fail.
            Assert.Throws<InvalidOperationException>(() => MachineProfileRegistry.ApproveAndActivate(candidate));

            // Rollback requires audit reason and restores exact baseline version.
            Assert.Throws<ArgumentException>(() => MachineProfileRegistry.RollbackTo(baseline.Version, "qa-admin", ""));
            Assert.Throws<ArgumentException>(() => MachineProfileRegistry.RollbackTo("", "qa-admin", "missing target"));
            var rolledBack = MachineProfileRegistry.RollbackTo(baseline.Version, "qa-admin", "Post-test rollback to baseline");
            Assert.Equal(baseline.Version, MachineProfileRegistry.Active.Version);
            Assert.Equal(candidateVersion, rolledBack.Governance.RollbackFromVersion);
            Assert.Equal(candidateVersion, MachineProfileRegistry.Active.Governance.RollbackFromVersion);
            Assert.Contains(MachineProfileRegistry.ListGovernanceAudit(), e => e.Action == "rollback" && e.PreviousVersion == candidateVersion);

            // Tampered SHA-256 must be rejected by ApproveAndActivate.
            var tampered = candidate with { Version = $"{candidateVersion}-bad", ProfileSha256 = new string('0', 64) };
            Assert.Throws<InvalidOperationException>(() => MachineProfileRegistry.ApproveAndActivate(tampered));
        }
        finally
        {
            if (MachineProfileRegistry.Active.Version != baseline.Version)
            {
                MachineProfileRegistry.RollbackTo(baseline.Version, "qa-admin", "Cleanup");
            }
        }
    }
}
