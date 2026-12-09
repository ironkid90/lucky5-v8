namespace Lucky5.Tests;

using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Data;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

public sealed class PostgresGameplayTests
{
    [PostgresFact]
    public async Task CommandReceiptAndDebitSurviveNewContexts()
    {
        var connection = Environment.GetEnvironmentVariable("LUCKY5_TEST_POSTGRES");

        var options = new DbContextOptionsBuilder<Lucky5DbContext>().UseNpgsql(connection).Options;
        var user = new User { Username = $"pg-{Guid.NewGuid():N}", PasswordHash = "fixture", IsOtpVerified = true };
        var machine = new Machine { Id = Random.Shared.Next(100_000, int.MaxValue), MinBet = 100, MaxBet = 300, BetIncrement = 100 };
        await using var setup = new Lucky5DbContext(options);
        await setup.Database.MigrateAsync();
        setup.AddRange(user, new MemberProfile { UserId = user.Id, Username = user.Username, WalletBalance = 1000m }, machine);
        await setup.SaveChangesAsync();
        await new EfCoreDataStore(setup, NullLogger<EfCoreDataStore>.Instance).AddSeatAsync(new MachineSeatLease
        {
            MachineId = machine.Id, UserId = user.Id, ConnectionId = "postgres-test", ExpiresUtc = DateTime.UtcNow.AddMinutes(5)
        });

        await using var first = new Lucky5DbContext(options);
        await using var second = new Lucky5DbContext(options);
        var a = Game(first, new MockEntropyGenerator(79908));
        var b = Game(second, new MockEntropyGenerator(79908));
        var opened = await Task.WhenAll(a.GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None),
            b.GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None));
        Xunit.Assert.Equal(opened[0].Session.SessionId, opened[1].Session.SessionId);
        await a.CashInAsync(user.Id, machine.Id, 150m, CancellationToken.None);
        var initial = await a.GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None);
        var reserve = Command("reserve_stake", initial.StateVersion, new Dictionary<string, object?> { ["bet_amount"] = 100 });
        var reserved = await a.SubmitCabinetCommandAsync(user.Id, reserve, CancellationToken.None);
        Xunit.Assert.True(reserved.Accepted, reserved.Error?.Message);
        var deal = Command("deal", reserved.StateVersion, new Dictionary<string, object?>
        {
            ["bet_amount"] = 100, ["reservation_id"] = reserved.Snapshot!.Credits.ReservationId,
            ["initialize_advised_holds"] = true
        });
        var receipts = await Task.WhenAll(a.SubmitCabinetCommandAsync(user.Id, deal, CancellationToken.None),
            b.SubmitCabinetCommandAsync(user.Id, deal, CancellationToken.None));
        Xunit.Assert.All(receipts, receipt => Xunit.Assert.True(receipt.Accepted, receipt.Error?.Message));
        Xunit.Assert.Contains(receipts, receipt => receipt.Status == "duplicate");
        var original = Xunit.Assert.Single(receipts, receipt => receipt.Status == "accepted");
        var advised = new[] { 0, 1, 2, 3 };
        Xunit.Assert.NotNull(original.Snapshot!.Hand.RoundId);
        Xunit.Assert.All(receipts, receipt => Xunit.Assert.Equal(advised, receipt.Snapshot!.Hand.HeldIndexes));

        await using var recovered = new Lucky5DbContext(options);
        var restored = await Game(recovered).GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None);
        Xunit.Assert.Equal("hold", restored.GameState);
        Xunit.Assert.Equal("50", restored.Credits.MachineCredits);
        Xunit.Assert.Equal(advised, restored.Hand.AdvisedHolds);
        Xunit.Assert.Equal(advised, restored.Hand.HeldIndexes);
        Xunit.Assert.Equal(1, await recovered.WalletLedgers.CountAsync(entry => entry.UserId == user.Id && entry.TransactionType == "Bet"));
        Xunit.Assert.Equal(1, await recovered.GameRounds.CountAsync(round => round.UserId == user.Id));

        var held = await b.SubmitCabinetCommandAsync(user.Id, Command("hold", restored.StateVersion,
            new Dictionary<string, object?> { ["round_id"] = restored.Hand.RoundId, ["hold_indexes"] = new[] { 0, 2 } }), CancellationToken.None);
        Xunit.Assert.True(held.Accepted, held.Error?.Message);
        Xunit.Assert.Equal(new[] { 0, 2 }, held.Snapshot!.Hand.HeldIndexes);
        AssertOriginalDeal(await a.SubmitCabinetCommandAsync(user.Id, deal, CancellationToken.None));

        await using (var restartedContext = new Lucky5DbContext(options))
        {
            var restarted = Game(restartedContext);
            AssertOriginalDeal(await restarted.SubmitCabinetCommandAsync(user.Id, deal, CancellationToken.None));
            var current = await restarted.GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None);
            Xunit.Assert.Equal(held.StateVersion, current.StateVersion);
            Xunit.Assert.Equal(original.Snapshot.Hand.RoundId, current.Hand.RoundId);
            Xunit.Assert.Equal(held.Snapshot.Hand.HeldIndexes, current.Hand.HeldIndexes);
            Xunit.Assert.Equal(1, await restartedContext.WalletLedgers.CountAsync(entry => entry.UserId == user.Id && entry.TransactionType == "Bet"));
            Xunit.Assert.Equal(1, await restartedContext.GameRounds.CountAsync(round => round.UserId == user.Id));
        }
        var expired = await recovered.Set<MachineSeatLease>().SingleAsync(row => row.MachineId == machine.Id);
        expired.ExpiresUtc = DateTime.UtcNow.AddSeconds(-1);
        await recovered.SaveChangesAsync();
        var leases = new Lucky5.Realtime.Services.DurableMachineSeats(
            new EfCoreDataStore(recovered, NullLogger<EfCoreDataStore>.Instance), Game(recovered));
        Xunit.Assert.True(await leases.ReleaseAsync(machine.Id, user.Id, expired.ConnectionId, true, CancellationToken.None));
        var completed = await recovered.GameRounds.AsNoTracking().SingleAsync(round => round.UserId == user.Id);
        Xunit.Assert.True(completed.IsCompleted);
        Xunit.Assert.Equal(completed.InitialCards[0], completed.FinalCards[0]);
        Xunit.Assert.Equal(completed.InitialCards[2], completed.FinalCards[2]);
        Xunit.Assert.Equal(0m, completed.OutstandingAward);
        var idle = await Game(recovered).GetCabinetSnapshotAsync(user.Id, machine.Id, CancellationToken.None);
        Xunit.Assert.Equal("idle", idle.GameState);
        Xunit.Assert.Equal("100", idle.Credits.LastPlayedStake);
        Xunit.Assert.Equal("0", idle.Credits.ReservedStake);
        Xunit.Assert.False(await leases.ReleaseAsync(machine.Id, user.Id, expired.ConnectionId, true, CancellationToken.None));

        CabinetCommandDto Command(string type, long version, Dictionary<string, object?> payload)
            => new("cabinet_command", "cabinet.v1", Guid.NewGuid(), type, initial.Session.SessionId, machine.Id,
                version, Guid.NewGuid().ToString("N"), version + 1, DateTime.UtcNow, payload);

        void AssertOriginalDeal(CabinetCommandResultDto replay)
        {
            Xunit.Assert.True(replay.Accepted);
            Xunit.Assert.Equal("duplicate", replay.Status);
            Xunit.Assert.Equal(original.CommandId, replay.CommandId);
            Xunit.Assert.Equal(original.IdempotencyKey, replay.IdempotencyKey);
            Xunit.Assert.Equal(original.StateVersion, replay.StateVersion);
            Xunit.Assert.Equal(original.SequenceNumber, replay.SequenceNumber);
            Xunit.Assert.Equal(original.Snapshot.StateVersion, replay.Snapshot!.StateVersion);
            Xunit.Assert.Equal(original.Snapshot.Hand.RoundId, replay.Snapshot.Hand.RoundId);
            Xunit.Assert.Equal(advised, replay.Snapshot.Hand.HeldIndexes);
            Xunit.Assert.Equal(advised, replay.Snapshot.Hand.AdvisedHolds);
            Xunit.Assert.Equal(original.Snapshot.Hand.Cards, replay.Snapshot.Hand.Cards);
        }
    }

    [PostgresFact]
    public async Task OperatorTransferAndReversalReconcileWithScopedStatements()
    {
        var options = new DbContextOptionsBuilder<Lucky5DbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("LUCKY5_TEST_POSTGRES")).Options;
        await using var setup = new Lucky5DbContext(options);
        await setup.Database.MigrateAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var admin = new User { Username = "admin-" + tag, Role = "admin", IsOtpVerified = true };
        var agent = new User { Username = "agent-" + tag, Role = "agent", IsOtpVerified = true };
        var other = new User { Username = "other-" + tag, Role = "agent", IsOtpVerified = true };
        var player = new User { Username = "player-" + tag, IsOtpVerified = true };
        var pool = new Agent { UserId = agent.Id, Code = "pool-" + tag, IsActive = true };
        var otherPool = new Agent { UserId = other.Id, Code = "other-" + tag, IsActive = true };
        setup.AddRange(admin, agent, other, player, pool, otherPool);
        await setup.SaveChangesAsync();
        setup.Add(new MemberProfile { UserId = player.Id, Username = player.Username, AgentId = pool.Id });
        await setup.SaveChangesAsync();

        await using var writer = new Lucky5DbContext(options);
        await using var reader = new Lucky5DbContext(options);
        var ops = new OperatorCreditService(new EfCoreDataStore(writer, NullLogger<EfCoreDataStore>.Instance));
        var review = new OperatorCreditService(new EfCoreDataStore(reader, NullLogger<EfCoreDataStore>.Instance));
        var funding = await ops.FundPoolAsync(admin.Id, pool.Id, Guid.NewGuid(), 10_000, "Initial limit", CancellationToken.None);
        Xunit.Assert.Equal(10_000m, funding.PoolBalance);
        var request = Guid.NewGuid();
        var sent = await ops.TransferAsync(agent.Id, pool.Id, player.Id, request, 3_000, "Player funding", CancellationToken.None);
        var retry = await review.TransferAsync(agent.Id, pool.Id, player.Id, request, 3_000, "Player funding", CancellationToken.None);
        Xunit.Assert.Equal(sent, retry);
        var collected = await ops.TransferAsync(agent.Id, pool.Id, player.Id, Guid.NewGuid(), -500, "Player collection", CancellationToken.None);
        Xunit.Assert.Equal(7_500m, collected.PoolBalance);
        Xunit.Assert.Equal(2_500m, collected.WalletBalance);
        await Xunit.Assert.ThrowsAsync<UnauthorizedAccessException>(() => review.ListAsync(other.Id, pool.Id, 50));
        await Xunit.Assert.ThrowsAsync<UnauthorizedAccessException>(() => review.TransferAsync(other.Id, otherPool.Id,
            player.Id, Guid.NewGuid(), 500, "Foreign player", CancellationToken.None));

        var reversed = await review.ReverseAsync(admin.Id, pool.Id, agent.Id, collected.RequestId,
            Guid.NewGuid(), "Reverse collection", CancellationToken.None);
        Xunit.Assert.Equal(7_000m, reversed.PoolBalance);
        Xunit.Assert.Equal(3_000m, reversed.WalletBalance);
        var statement = await review.ListAsync(agent.Id, pool.Id, 50);
        Xunit.Assert.Equal(4, statement.Count);
        Xunit.Assert.Equal(7_000m, statement.Sum(row => row.PoolDelta));
        Xunit.Assert.Equal(3_000m, statement.Sum(row => row.WalletDelta));
        var reconciliation = await review.ReconcileAsync(agent.Id, pool.Id,
            DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
        Xunit.Assert.Equal(0m, reconciliation.OpeningBalance);
        Xunit.Assert.Equal(7_000m, reconciliation.ClosingBalance);
        Xunit.Assert.Equal(0m, reconciliation.Discrepancy);
        Xunit.Assert.Equal(4, reconciliation.ReceiptCount);
    }

    [PostgresFact]
    public async Task CompetingSeatsAndStaleConnectionsRespectTheCurrentOwner()
    {
        var options = new DbContextOptionsBuilder<Lucky5DbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("LUCKY5_TEST_POSTGRES")).Options;
        await using var setup = new Lucky5DbContext(options);
        await setup.Database.MigrateAsync();
        var machine = new Machine { Id = Random.Shared.Next(100_000, int.MaxValue) };
        setup.Add(machine);
        await setup.SaveChangesAsync();
        await using var left = new Lucky5DbContext(options);
        await using var right = new Lucky5DbContext(options);
        var a = new Lucky5.Realtime.Services.DurableMachineSeats(
            new EfCoreDataStore(left, NullLogger<EfCoreDataStore>.Instance), Game(left));
        var b = new Lucky5.Realtime.Services.DurableMachineSeats(
            new EfCoreDataStore(right, NullLogger<EfCoreDataStore>.Instance), Game(right));
        var owners = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var attempts = await Task.WhenAll(a.ClaimAsync(machine.Id, owners[0], "left", CancellationToken.None),
            b.ClaimAsync(machine.Id, owners[1], "right", CancellationToken.None));
        Xunit.Assert.Single(attempts, accepted => accepted);
        var i = attempts[0] ? 0 : 1;
        left.ChangeTracker.Clear();
        right.ChangeTracker.Clear();
        Xunit.Assert.True(await b.ClaimAsync(machine.Id, owners[i], "reconnected", CancellationToken.None));
        left.ChangeTracker.Clear();
        Xunit.Assert.False(await a.ReleaseAsync(machine.Id, owners[i], i == 0 ? "left" : "right",
            expiredOnly: false, CancellationToken.None));
    }

    private static GameService Game(Lucky5DbContext context, IEntropyGenerator? entropy = null)
        => new(new EfCoreDataStore(context, NullLogger<EfCoreDataStore>.Instance),
            entropy ?? new DefaultEntropyGenerator(), new InMemoryMachineStateCache(new MachineCacheTtlOptions()), new SpectatorTracker());
}

public sealed class PostgresFactAttribute : Xunit.FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LUCKY5_TEST_POSTGRES")))
            Skip = "Set LUCKY5_TEST_POSTGRES to a disposable PostgreSQL database.";
    }
}
