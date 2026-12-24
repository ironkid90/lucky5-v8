namespace Lucky5.Tests;

using Lucky5.Api.Models;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

public class AdminOperationsTests
{
    [Fact]
    public void AdminRolePolicySeparatesAdminAuditorTesterAndReadOnlyDefaults()
    {
        Assert.True(AdminRolePolicy.CanRead("admin"));
        Assert.True(AdminRolePolicy.CanWrite("admin"));
        Assert.False(new AdminRoleInfoDto(Guid.NewGuid(), "admin", false, AdminRolePolicy.CapabilitiesFor("admin")).ReadOnly);

        Assert.True(AdminRolePolicy.CanRead("auditor"));
        Assert.False(AdminRolePolicy.CanWrite("auditor"));
        Assert.Contains("audit:read", AdminRolePolicy.CapabilitiesFor("auditor"));
        Assert.DoesNotContain("qa:actions", AdminRolePolicy.CapabilitiesFor("auditor"));
        Assert.True(new AdminRoleInfoDto(Guid.NewGuid(), "auditor", true, AdminRolePolicy.CapabilitiesFor("auditor")).ReadOnly);

        Assert.False(AdminRolePolicy.CanRead("tester"));
        Assert.True(AdminRolePolicy.CanRead("tester", allowTester: true));
        Assert.False(AdminRolePolicy.CanWrite("tester"));
        Assert.Contains("machines:read", AdminRolePolicy.CapabilitiesFor("tester"));
        Assert.Contains("rounds:replay", AdminRolePolicy.CapabilitiesFor("tester"));
        Assert.DoesNotContain("audit:read", AdminRolePolicy.CapabilitiesFor("tester"));

        Assert.False(AdminRolePolicy.CanRead("player", allowTester: true));
        Assert.False(AdminRolePolicy.CanWrite("player"));
        Assert.Empty(AdminRolePolicy.CapabilitiesFor("player"));
    }

    [Fact]
    public async Task AdminServiceAcceptsAuditorAndTesterRoles()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var admin = new AdminService(store, persistence: adapter);
        var testerId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var adminId = Guid.Parse("00000000-0000-0000-0000-000000000001");

        var auditor = await admin.SetUserRoleAsync(adminId, testerId, "Auditor", CancellationToken.None);
        Assert.Equal("auditor", auditor.Role);
        var readOnlyTester = await admin.SetUserRoleAsync(adminId, testerId, "Tester", CancellationToken.None);
        Assert.Equal("tester", readOnlyTester.Role);
        await Assert.ThrowsAsync<ArgumentException>(() => admin.SetUserRoleAsync(adminId, testerId, "superuser", CancellationToken.None));
    }

    [Fact]
    public async Task AdminDashboardExposesObservedRtpSampleSizeAndConfidenceStatus()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var admin = new AdminService(store, persistence: adapter);
        var ledger = store.MachineLedgers[1];
        ledger.CapitalIn = 15_000m;
        ledger.CapitalOut = 31_200m;
        ledger.RoundCount = 3;

        var dashboard = await admin.GetDashboardAsync(CancellationToken.None);

        Assert.Equal(2.08m, dashboard.ObservedRtp);
        Assert.Equal(3, dashboard.ObservedRtpSampleSize);
        Assert.True(dashboard.ObservedRtpMinimumSampleSize > 3);
        Assert.False(dashboard.ObservedRtpSufficientSample);
        Assert.Equal("insufficient-sample", dashboard.ObservedRtpConfidenceStatus);

        ledger.RoundCount = dashboard.ObservedRtpMinimumSampleSize;
        dashboard = await admin.GetDashboardAsync(CancellationToken.None);
        Assert.True(dashboard.ObservedRtpSufficientSample);
        Assert.Equal("minimum-sample-met", dashboard.ObservedRtpConfidenceStatus);
    }

    [Fact]
    public async Task AdminDashboardUsesConfiguredMinimumObservedRtpSampleSize()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Game:MinimumObservedRtpSampleSize"] = "7" })
            .Build();
        var admin = new AdminService(store, persistence: adapter, configuration: configuration);
        var ledger = store.MachineLedgers[1];
        ledger.CapitalIn = 15_000m;
        ledger.CapitalOut = 12_000m;
        ledger.RoundCount = 6;

        var dashboard = await admin.GetDashboardAsync(CancellationToken.None);
        Assert.Equal(7, dashboard.ObservedRtpMinimumSampleSize);
        Assert.False(dashboard.ObservedRtpSufficientSample);
        Assert.Equal("insufficient-sample", dashboard.ObservedRtpConfidenceStatus);

        ledger.RoundCount = 7;
        dashboard = await admin.GetDashboardAsync(CancellationToken.None);
        Assert.True(dashboard.ObservedRtpSufficientSample);
        Assert.Equal("minimum-sample-met", dashboard.ObservedRtpConfidenceStatus);
    }

    [Fact]
    public async Task MachineOverviewReportsConfigVersionDeployedShaConnectionsAndLiabilities()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var admin = new AdminService(store, persistence: adapter);
        var operations = new AdminOperationsService(adapter, admin);
        var userId = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var roundId = Guid.NewGuid();
        store.ActiveRounds[roundId] = new GameRound
        {
            RoundId = roundId,
            UserId = userId,
            MachineId = 1,
            BetAmount = 2500m,
            WinAmount = 5000m,
            SettledAmount = 2000m,
            IsCompleted = false,
            IsPayoutSettled = false
        };
        store.MachineSessions[Guid.NewGuid()] = new MachineSessionState
        {
            SessionId = Guid.NewGuid(),
            UserId = userId,
            MachineId = 1,
            MachineCredits = 1200m,
            ReservedStake = 300m
        };

        var rows = await operations.GetMachineOverviewsAsync();
        var machine1 = rows.Single(row => row.MachineId == 1);
        Assert.Equal(MachineProfileRegistry.Active.Version, machine1.ConfigVersion);
        Assert.Equal(MachineProfileRegistry.Active.ProfileSha256, machine1.ConfigSha256);
        Assert.False(string.IsNullOrWhiteSpace(machine1.DeployedSha));
        Assert.Equal(roundId, machine1.CurrentRoundId);
        Assert.Equal("in_progress", machine1.CurrentRoundState);
        Assert.Equal(1, machine1.ActiveRounds);
        Assert.Equal(1, machine1.ActiveConnections);
        Assert.Equal(3300m, machine1.PendingLiabilities);
    }

    [Fact]
    public async Task QaActionsRequireConfirmationAndReasonThenMutateAndAudit()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var admin = new AdminService(store, persistence: adapter);
        var operations = new AdminOperationsService(adapter, admin);
        var adminId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var testerId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var initialBalance = store.MemberProfiles[testerId].WalletBalance;

        await Assert.ThrowsAsync<ArgumentException>(() => operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("simulated_credit_seed", 1, testerId, 5000m, "", false), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("simulated_credit_seed", 1, testerId, 5000m, "QA test", false), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("simulated_credit_seed", 1, testerId, 5000m, "", true), CancellationToken.None));

        var seed = await operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("simulated_credit_seed", 1, testerId, 5000m, "QA seed reason", true), CancellationToken.None);
        Assert.Equal("succeeded", seed.Outcome);
        Assert.Equal(initialBalance + 5000m, seed.WalletBalance);
        Assert.Equal(initialBalance + 5000m, store.MemberProfiles[testerId].WalletBalance);
        Assert.Contains(store.Ledger, row => row.UserId == testerId && row.Type == "QaSimulatedCreditSeed" && row.Amount == 5000m);

        var disable = await operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("cabinet_disable", 2, null, null, "QA maintenance window", true), CancellationToken.None);
        Assert.Equal("succeeded", disable.Outcome);
        Assert.False(store.Machines[2].IsOpen);
        Assert.False(disable.Machine!.IsOpen);

        var enable = await operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("cabinet_enable", 2, null, null, "QA maintenance complete", true), CancellationToken.None);
        Assert.True(store.Machines[2].IsOpen);
        Assert.True(enable.Machine!.IsOpen);

        var reset = await operations.RunQaActionAsync(adminId,
            new AdminQaActionRequest("temporary_reset", 1, null, null, "QA reset", true), CancellationToken.None);
        Assert.Equal("succeeded", reset.Outcome);
        Assert.Equal(0, store.MachineLedgers[1].RoundCount);
    }

    [Fact]
    public async Task RoundInspectorReportsPostingsCommandsTakeHalfAndRecordedFactReplay()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var admin = new AdminService(store, persistence: adapter);
        var operations = new AdminOperationsService(adapter, admin);
        var userId = Guid.Parse("10000000-0000-0000-0000-000000000002");
        var roundId = Guid.NewGuid();
        var dealt = FiveCardDrawEngine.DealFiveCardDraw(424242UL, "opening-hand");
        var held = FiveCardDrawEngine.Reduce(dealt, new RoundAction(RoundActionKind.SetHoldMask, HoldMask: [false, false, false, false, false]));
        var settled = FiveCardDrawEngine.Reduce(held, new RoundAction(RoundActionKind.Draw));
        store.Users[userId] = new User { Id = userId, Username = "round-inspector", Role = "Player", IsOtpVerified = true };
        store.ActiveRounds[roundId] = new GameRound
        {
            RoundId = roundId,
            UserId = userId,
            MachineId = 1,
            RulesVersion = "rules-test",
            BetAmount = 2500m,
            InitialCards = dealt.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
            FinalCards = settled.Hand.Select(card => card.ToLegacyPokerCard()).ToList(),
            HandRank = FiveCardDrawEngine.EvaluateHand(settled.Hand).Category.ToString(),
            WinAmount = 5000m,
            OriginalWinAmount = 5000m,
            SettledAmount = 2500m,
            IsPayoutSettled = true,
            IsCompleted = true,
            EnteredDoubleUp = true,
            TakeHalfUsed = true,
            LastTakeHalfStep = 0,
            CleanRoomState = dealt,
            DoubleUpSession = Lucky5DoubleUpEngine.Start(5000, 424243UL, closeThreshold: 10_000_000) with
            {
                CurrentRoundIndex = 1,
                SwitchCountInRound = 1,
                CurrentAmount = 2500,
                CashoutCredits = 2500
            }
        };
        var roundRef = roundId.ToString("N");
        store.Ledger.Add(new WalletLedgerEntry { UserId = userId, Amount = -2500m, Type = "Bet", Reference = roundRef, BalanceAfter = 7500m });
        store.Ledger.Add(new WalletLedgerEntry { UserId = userId, Amount = -2500m, Type = "DrawBet", Reference = roundRef, BalanceAfter = 5000m });
        store.Ledger.Add(new WalletLedgerEntry { UserId = userId, Amount = 2500m, Type = "TakeHalf", Reference = roundRef, BalanceAfter = 7500m });
        store.CabinetCommandRecords[$"{userId:N}:{Guid.NewGuid():N}:k1"] = new CabinetCommandRecord
        {
            UserId = userId,
            MachineId = 1,
            CommandId = Guid.NewGuid(),
            IdempotencyKey = "k1",
            CommandType = "deal",
            ExpectedStateVersion = 0,
            StateVersion = 1,
            SequenceNumber = 1,
            Accepted = true,
            Status = "accepted",
            ResultJson = $"{{\"snapshot\":{{\"roundId\":\"{roundId:D}\"}}}}",
            CreatedUtc = DateTime.UtcNow
        };
        store.CabinetCommandRecords[$"{userId:N}:{Guid.NewGuid():N}:k2"] = new CabinetCommandRecord
        {
            UserId = userId,
            MachineId = 1,
            CommandId = Guid.NewGuid(),
            IdempotencyKey = "k2",
            CommandType = "draw",
            ExpectedStateVersion = 1,
            StateVersion = 1,
            SequenceNumber = 1,
            Accepted = false,
            Status = "stale_state",
            ResultJson = $"{{\"error\":{{\"code\":\"STALE_STATE\"}},\"snapshot\":{{\"roundId\":\"{roundId:N}\"}}}}",
            CreatedUtc = DateTime.UtcNow.AddSeconds(1)
        };
        store.CabinetEventRecords.Enqueue(new CabinetEventRecord
        {
            UserId = userId,
            MachineId = 1,
            EventType = "reconnect",
            StateVersion = 2,
            SequenceNumber = 2,
            PayloadJson = $"{{\"roundId\":\"{roundId:N}\"}}",
            CreatedUtc = DateTime.UtcNow.AddSeconds(2)
        });

        var inspector = await operations.GetRoundInspectorAsync(roundId);
        Assert.Equal(roundId, inspector.RoundId);
        Assert.Equal("round-inspector", inspector.Username);
        Assert.Equal(5000m, inspector.TotalDebits);
        Assert.Equal(2500m, inspector.TotalAwards);
        Assert.Single(inspector.DoubleUpChain.TakeHalfPostings);
        Assert.Equal(2, inspector.Commands.Count);
        Assert.Equal(1, inspector.RetryCount);
        Assert.Equal(2, inspector.ReconnectCount);
        Assert.Equal("STALE_STATE", inspector.Commands.Last().ErrorCode);
        Assert.True(inspector.ReplayMatchesRecordedFacts);
        Assert.Contains("no new random draw", inspector.ReplayNote);

        var replay = await operations.ReplayRecordedRoundAsync(roundId);
        Assert.True(replay.Matches);
        Assert.True(replay.ReplayedFromRecordedFacts);
        Assert.Equal(settled.Hand.Select(c => c.ToLegacyPokerCard().Code), replay.FinalCards.Select(c => c.Code));
    }

    [Fact]
    public void AgentRegistryEnforcesOwnershipLeasesHeartbeatsPauseStopDuplicatesAndRedaction()
    {
        var registry = new AgentOperationsRegistry();
        var adminId = Guid.NewGuid();
        var view = registry.Register(adminId, new AgentRegistrationRequest(
            "agent-m6-a", "Builder A", "owner-a", ["build", "test"], "m6-admin-agents", "d0f6604", "task-m6", "Milestone 6",
            EvidencePath: "C:\\Users\\alice\\evidence.json", BlockerState: "token=supersecret123", LeaseSeconds: 300));
        var entry = Assert.Single(view.Agents);
        Assert.Equal("running", entry.Status);
        Assert.Equal(1, view.ActiveLeases);
        Assert.Equal("<redacted-user-path>\\evidence.json", entry.EvidencePath);
        Assert.Equal("token=<redacted>", entry.BlockerState);
        Assert.DoesNotContain("supersecret123", entry.BlockerState);

        Assert.Throws<InvalidOperationException>(() => registry.Register(adminId, new AgentRegistrationRequest(
            "agent-m6-b", "Builder B", "owner-b", ["build"], "m6-admin-agents", "d0f6604", "task-other", "Other task")));
        Assert.Throws<InvalidOperationException>(() => registry.Register(adminId, new AgentRegistrationRequest(
            "agent-m6-b", "Builder B", "owner-b", ["build"], "other-branch", "d0f6604", "task-m6", "Milestone 6")));

        var sameCommitView = registry.Register(adminId, new AgentRegistrationRequest(
            "agent-m6-b", "Builder B", "owner-b", ["review"], "review-branch", "d0f6604", "task-m6-review", "Milestone 6 review"));
        Assert.Equal(2, sameCommitView.Agents.Count);
        Assert.Equal(2, sameCommitView.DuplicateWorkCount);
        Assert.All(sameCommitView.Agents, a => Assert.True(a.DuplicateWorkDetected));

        var heart = registry.Heartbeat(adminId, "agent-m6-a", new AgentHeartbeatRequest(BlockerState: "unblocked", LeaseSeconds: 600));
        Assert.True(heart.Agents.Single(a => a.AgentId == "agent-m6-a").LeaseExpiresUtc > DateTime.UtcNow.AddMinutes(5));

        var paused = registry.Pause(adminId, "agent-m6-a", "Testing pause control");
        Assert.Equal("paused", paused.Agents.Single(a => a.AgentId == "agent-m6-a").Status);
        var resumed = registry.Resume(adminId, "agent-m6-a", "Testing resume control");
        Assert.Equal("running", resumed.Agents.Single(a => a.AgentId == "agent-m6-a").Status);

        var stopped = registry.Stop(adminId, "agent-m6-a", "Testing stop control");
        Assert.Equal("stopped", stopped.Agents.Single(a => a.AgentId == "agent-m6-a").Status);
        Assert.Throws<InvalidOperationException>(() => registry.Heartbeat(adminId, "agent-m6-a", new AgentHeartbeatRequest()));
        Assert.Contains(registry.ListAudit(), ev => ev.Action == "stop" && ev.AgentId == "agent-m6-a");
        Assert.Contains(registry.ListAudit(), ev => ev.Action == "register" && ev.AgentId == "agent-m6-b");
    }
}
