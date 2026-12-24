namespace Lucky5.Tests;

using Lucky5.Api.Middleware;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public class AuditObservabilityTests
{
    [Fact]
    public async Task ExactlyOnceSettlementAndImmutableTransactionIdsPreserveInvariantsAcrossDuplicateReplays()
    {
        var store = new InMemoryDataStore();
        var adapter = new InMemoryDataStoreAdapter(store);
        var game = new GameService(adapter, new DefaultEntropyGenerator());
        var admin = new AdminService(store, persistence: adapter);
        var userId = Guid.NewGuid();
        SeedPlayer(store, userId, "audit-invariants", walletBalance: 100_000m);
        var machine = store.Machines.Values.OrderBy(m => m.Id).First();
        var session = await game.GetMachineSessionAsync(userId, machine.Id, CancellationToken.None);
        var snapshot = await game.GetCabinetSnapshotAsync(userId, machine.Id, CancellationToken.None);

        var cashIn = BuildCommand("cash_in", machine.Id, session.SessionId, snapshot.StateVersion,
            new Dictionary<string, object?> { ["amount"] = "10000" }, machine.Id);
        var cashResult = await game.SubmitCabinetCommandAsync(userId, cashIn, CancellationToken.None);
        Assert.True(cashResult.Accepted);
        var ledgerCountAfterCash = store.Ledger.Count(row => row.UserId == userId);
        var duplicateCash = await game.SubmitCabinetCommandAsync(userId, cashIn, CancellationToken.None);
        Assert.Equal("duplicate", duplicateCash.Status);
        Assert.Equal(cashResult.StateVersion, duplicateCash.StateVersion);
        Assert.Equal(ledgerCountAfterCash, store.Ledger.Count(row => row.UserId == userId));
        Assert.Equal(90_000m, store.MemberProfiles[userId].WalletBalance);

        var reserve = BuildCommand("reserve_stake", machine.Id, session.SessionId, cashResult.StateVersion,
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet }, machine.Id);
        var reserveResult = await game.SubmitCabinetCommandAsync(userId, reserve, CancellationToken.None);
        Assert.True(reserveResult.Accepted);
        var reservedSession = GetSession(store, userId, machine.Id);
        var reservationId = reservedSession.ReservationId!.Value;
        Assert.Equal(machine.MinBet, reservedSession.ReservedStake);
        var duplicateReserve = await game.SubmitCabinetCommandAsync(userId, reserve, CancellationToken.None);
        Assert.Equal("duplicate", duplicateReserve.Status);
        Assert.Equal(machine.MinBet, GetSession(store, userId, machine.Id).ReservedStake);

        var deal = BuildCommand("deal", machine.Id, session.SessionId, reserveResult.StateVersion,
            new Dictionary<string, object?> { ["bet_amount"] = machine.MinBet, ["reservation_id"] = reservationId }, machine.Id);
        var dealResult = await game.SubmitCabinetCommandAsync(userId, deal, CancellationToken.None);
        Assert.True(dealResult.Accepted);
        var roundId = dealResult.Snapshot!.Hand.RoundId!.Value;
        Assert.NotEqual(Guid.Empty, roundId);
        var ledgerAfterDeal = store.Ledger.Count(row => row.UserId == userId);
        var duplicateDeal = await game.SubmitCabinetCommandAsync(userId, deal, CancellationToken.None);
        Assert.Equal("duplicate", duplicateDeal.Status);
        Assert.Equal(roundId, duplicateDeal.Snapshot!.Hand.RoundId);
        Assert.Equal(ledgerAfterDeal, store.Ledger.Count(row => row.UserId == userId));

        var draw = BuildCommand("draw", machine.Id, session.SessionId, dealResult.StateVersion,
            new Dictionary<string, object?> { ["round_id"] = roundId, ["hold_indexes"] = Array.Empty<int>() },
            machine.Id, roundId);
        var drawResult = await game.SubmitCabinetCommandAsync(userId, draw, CancellationToken.None);
        Assert.True(drawResult.Accepted);
        var ledgerAfterDraw = store.Ledger.Count(row => row.UserId == userId);
        var creditsAfterDraw = GetSession(store, userId, machine.Id).MachineCredits;
        var duplicateDraw = await game.SubmitCabinetCommandAsync(userId, draw, CancellationToken.None);
        Assert.Equal("duplicate", duplicateDraw.Status);
        Assert.Equal(ledgerAfterDraw, store.Ledger.Count(row => row.UserId == userId));
        Assert.Equal(creditsAfterDraw, GetSession(store, userId, machine.Id).MachineCredits);

        var round = store.ActiveRounds[roundId];
        var currentVersion = drawResult.StateVersion;
        if (!round.IsPayoutSettled && round.OutstandingAward > 0m)
        {
            var takeScore = BuildCommand("take_score", machine.Id, session.SessionId, currentVersion,
                new Dictionary<string, object?> { ["round_id"] = roundId }, machine.Id, roundId);
            var settled = await game.SubmitCabinetCommandAsync(userId, takeScore, CancellationToken.None);
            Assert.True(settled.Accepted);
            var ledgerAfterSettle = store.Ledger.Count(row => row.UserId == userId);
            var dupSettle = await game.SubmitCabinetCommandAsync(userId, takeScore, CancellationToken.None);
            Assert.Equal("duplicate", dupSettle.Status);
            Assert.Equal(ledgerAfterSettle, store.Ledger.Count(row => row.UserId == userId));
        }

        var finalRound = store.ActiveRounds[roundId];
        Assert.True(finalRound.IsCompleted);
        Assert.Equal(0m, finalRound.OutstandingAward);
        Assert.Equal(roundId, finalRound.RoundId);

        var roundKey = roundId.ToString("N");
        var roundLedger = store.Ledger.Where(row => row.UserId == userId && row.Reference == roundKey).ToArray();
        Assert.NotEmpty(roundLedger);
        Assert.All(roundLedger, row => Assert.NotEqual(Guid.Empty, row.Id));
        Assert.Equal(roundLedger.Length, roundLedger.Select(row => row.Id).Distinct().Count());
        Assert.Contains(roundLedger, row => row.Type == "Bet" && row.Amount == -machine.MinBet);

        var finalSession = GetSession(store, userId, machine.Id);
        var finalWallet = store.MemberProfiles[userId].WalletBalance;
        Assert.True(finalWallet >= 0m);
        Assert.True(finalSession.MachineCredits >= 0m);
        Assert.Equal(0m, finalSession.ReservedStake);

        var detail = await admin.GetUserDetailAsync(userId, CancellationToken.None);
        Assert.Equal(0m, detail.MachineCreditReconciliation.Difference);
        Assert.Equal(0m, detail.MachineCreditReconciliation.PendingAwards);
        Assert.DoesNotContain(detail.ActiveRounds, r => r.RoundId == roundId);
        Assert.Equal(10_000m, detail.MachineCreditReconciliation.CashIn);
        Assert.Equal(90_000m + detail.MachineCreditReconciliation.CashOut, finalWallet);
    }

    [Fact]
    public async Task ErrorResponsesIncludeStatusAndTraceIdWithoutLeakingPersonalContent()
    {
        var context = new DefaultHttpContext();
        context.TraceIdentifier = "0HN7TEST:00000001";
        context.Response.Body = new MemoryStream();
        var middleware = new ApiExceptionMiddleware(_ => throw new Exception("C:\\Users\\alice\\secret.txt token=supersecret123 player@example.test"), NullLogger<ApiExceptionMiddleware>.Instance);

        await middleware.InvokeAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();

        Assert.Equal(500, context.Response.StatusCode);
        Assert.Contains("0HN7TEST:00000001", body);
        Assert.Contains("TraceId", body);
        Assert.Contains("Unexpected server error", body);
        Assert.DoesNotContain("alice", body);
        Assert.DoesNotContain("supersecret123", body);
        Assert.DoesNotContain("player@example.test", body);
    }

    [Fact]
    public async Task AuditServiceRedactsSensitiveMetadataAndBoundsFreeText()
    {
        var store = new InMemoryDataStore();
        var audit = new AdminAuditService(store, new InMemoryDataStoreAdapter(store));
        var entry = await audit.AppendAsync(new AdminAuditWriteDto(
            Guid.NewGuid(), "admin", "test.action", "machine", "1",
            Reason: new string('x', 500),
            Metadata: new Dictionary<string, string>
            {
                ["password"] = "super-secret-password",
                ["api_token"] = "tok_123456789",
                ["safe_key"] = "visible"
            }), CancellationToken.None);
        Assert.Equal("<redacted>", entry.Metadata["password"]);
        Assert.Equal("<redacted>", entry.Metadata["api_token"]);
        Assert.Equal("visible", entry.Metadata["safe_key"]);
        Assert.Equal(300, entry.Reason.Length);
    }

    private static CabinetCommandDto BuildCommand(string type, int machineId, Guid sessionId, long expectedVersion,
        IReadOnlyDictionary<string, object?> payload, int cabinetId, Guid? roundId = null)
        => new(
            MessageType: "cabinet_command",
            SchemaVersion: "cabinet.v1",
            CommandId: Guid.NewGuid(),
            CommandType: type,
            SessionId: sessionId,
            MachineId: machineId,
            ExpectedStateVersion: expectedVersion,
            IdempotencyKey: Guid.NewGuid().ToString("N"),
            ClientSequenceNumber: 1,
            SentAtUtc: DateTime.UtcNow,
            Payload: payload,
            Timestamp: DateTime.UtcNow,
            CabinetId: cabinetId,
            RoundId: roundId);

    private static MachineSessionState GetSession(InMemoryDataStore store, Guid userId, int machineId)
        => store.MachineSessions.Values.First(session => session.UserId == userId && session.MachineId == machineId);

    private static void SeedPlayer(InMemoryDataStore store, Guid userId, string username, decimal walletBalance)
    {
        var user = new User
        {
            Id = userId,
            Username = username,
            PhoneNumber = "+96100000099",
            PasswordHash = "test-hash",
            IsOtpVerified = true,
            Role = "Player"
        };
        store.Profiles[userId] = user;
        store.Users[userId] = user;
        store.MemberProfiles[userId] = new MemberProfile
        {
            UserId = userId,
            Username = username,
            DisplayName = username,
            Email = $"{username}@lucky5.local",
            PhoneNumber = user.PhoneNumber,
            WalletBalance = walletBalance,
            Credit = 0m,
            LastSeenUtc = DateTime.UtcNow
        };
    }
}
