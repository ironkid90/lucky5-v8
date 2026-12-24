namespace Lucky5.Infrastructure.Services;

using System.Text.Json;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Interfaces;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;

public sealed class AdminOperationsService(
    IDataStore accounts,
    IAdminService adminService)
{
    private const string ReplayNote =
        "Replayed deterministically from recorded SeedToken, Deck, InitialCards, and Held mask; no new random draw was generated.";

    public async Task<IReadOnlyList<AdminMachineOverviewDto>> GetMachineOverviewsAsync(CancellationToken ct = default)
    {
        var machines = (await accounts.GetMachinesAsync()).OrderBy(m => m.Id).ToArray();
        var sessions = await accounts.GetAllMachineSessionsAsync();
        var rounds = await accounts.ListRoundsAsync();
        var profile = MachineProfileRegistry.Active;
        var deployedSha = GetDeployedSha();
        var result = new List<AdminMachineOverviewDto>(machines.Length);

        foreach (var machine in machines)
        {
            var ledger = await accounts.GetOrInitializeMachineLedgerAsync(machine.Id);
            var machineRounds = rounds.Where(r => r.MachineId == machine.Id).ToArray();
            var activeRounds = machineRounds.Where(r => !r.IsCompleted || r.OutstandingAward > 0m).ToArray();
            var currentRound = activeRounds.OrderByDescending(r => r.CreatedUtc).FirstOrDefault()
                ?? machineRounds.OrderByDescending(r => r.CreatedUtc).FirstOrDefault();
            var machineSessions = sessions.Where(s => s.MachineId == machine.Id).ToArray();
            var activeConnections = machineSessions.Count(s => s.MachineCredits > 0m || s.ReservedStake > 0m || s.IsMachineClosed);
            var pendingAwards = machineRounds.Sum(r => r.OutstandingAward);
            var pendingReservations = machineSessions.Sum(s => s.ReservedStake);
            result.Add(new AdminMachineOverviewDto(
                machine.Id,
                machine.Name,
                machine.IsOpen,
                profile.Version,
                profile.ProfileSha256,
                deployedSha,
                currentRound?.RoundId,
                activeRounds.Length > 0 ? "in_progress" : "idle",
                activeConnections,
                activeRounds.Length,
                pendingAwards + pendingReservations,
                ledger.RoundCount,
                ledger.DoorState.ToString(),
                machineRounds.Length > 0 ? machineRounds.Max(r => r.CreatedUtc) : null));
        }

        return result;
    }

    public async Task<IReadOnlyList<AdminRoundSummaryDto>> ListRecentRoundsAsync(int? machineId, int take = 50, CancellationToken ct = default)
    {
        var bounded = Math.Clamp(take, 1, 200);
        var machines = (await accounts.GetMachinesAsync()).ToDictionary(m => m.Id, m => m.Name);
        var users = (await accounts.ListUsersAsync()).ToDictionary(u => u.Id, u => u.Username);
        var rounds = await accounts.ListRoundsAsync();
        return rounds
            .Where(r => !machineId.HasValue || r.MachineId == machineId.Value)
            .OrderByDescending(r => r.CreatedUtc)
            .Take(bounded)
            .Select(r => new AdminRoundSummaryDto(
                r.RoundId,
                r.MachineId,
                machines.GetValueOrDefault(r.MachineId, $"Machine {r.MachineId}"),
                r.UserId,
                users.GetValueOrDefault(r.UserId, r.UserId.ToString("N")),
                r.BetAmount,
                r.HandRank,
                r.WinAmount,
                r.SettledAmount,
                r.OutstandingAward,
                r.IsCompleted,
                r.IsPayoutSettled,
                r.EnteredDoubleUp,
                r.CreatedUtc))
            .ToArray();
    }

    public async Task<AdminRoundInspectorDto> GetRoundInspectorAsync(Guid roundId, CancellationToken ct = default)
    {
        var round = await accounts.GetRoundAsync(roundId) ?? throw new KeyNotFoundException("Round not found");
        var machine = await accounts.GetMachineAsync(round.MachineId);
        var user = await accounts.GetUserByIdAsync(round.UserId);
        var profile = MachineProfileRegistry.Active;
        var roundKeyN = round.RoundId.ToString("N");
        var roundKeyD = round.RoundId.ToString("D");

        var ledger = await accounts.GetWalletLedgerEntriesAsync(round.UserId);
        var postings = ledger
            .Where(e => string.Equals(e.Reference, roundKeyN, StringComparison.OrdinalIgnoreCase)
                || string.Equals(e.Reference, roundKeyD, StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.CreatedUtc)
            .Select(ToPosting)
            .ToArray();
        var totalDebits = postings.Where(p => p.Type is "Bet" or "DrawBet").Sum(p => Math.Abs(p.Amount));
        var totalAwards = postings.Where(p => p.Type is "Cashout" or "TakeHalf" or "DoubleUpCashout").Sum(p => p.Amount);
        var takeHalfPostings = postings.Where(p => p.Type == "TakeHalf").ToArray();

        var commandRecords = await accounts.ListCabinetCommandRecordsAsync(round.MachineId, 1000);
        var matchedCommands = commandRecords
            .Where(c => c.UserId == round.UserId
                && (c.ResultJson.Contains(roundKeyN, StringComparison.OrdinalIgnoreCase)
                    || c.ResultJson.Contains(roundKeyD, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.CreatedUtc)
            .ToArray();
        if (matchedCommands.Length == 0)
        {
            matchedCommands = commandRecords
                .Where(c => c.UserId == round.UserId
                    && c.CreatedUtc >= round.CreatedUtc.AddSeconds(-2)
                    && c.CreatedUtc <= round.CreatedUtc.AddMinutes(5))
                .OrderBy(c => c.CreatedUtc)
                .ToArray();
        }

        var commands = matchedCommands.Select(record =>
        {
            var errorCode = ReadErrorCode(record.ResultJson);
            return new AdminRoundCommandDto(
                record.CommandId,
                record.IdempotencyKey,
                record.CommandType,
                record.SessionId,
                record.ExpectedStateVersion,
                record.StateVersion,
                record.SequenceNumber,
                record.Accepted,
                record.Status,
                errorCode,
                record.CreatedUtc,
                record.CompletedUtc,
                string.Equals(record.Status, "duplicate", StringComparison.OrdinalIgnoreCase));
        }).ToArray();

        var eventRecords = await accounts.ListCabinetEventRecordsAsync(round.MachineId, 1000);
        var events = eventRecords
            .Where(e => e.UserId == round.UserId
                && (e.PayloadJson.Contains(roundKeyN, StringComparison.OrdinalIgnoreCase)
                    || e.PayloadJson.Contains(roundKeyD, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => e.CreatedUtc)
            .Select(e => new AdminRoundEventDto(e.EventId, e.EventType, e.StateVersion, e.SequenceNumber, e.CreatedUtc, e.PublishedUtc))
            .ToArray();

        var retryCount = commands.Count(c => c.IsRetry || !c.Accepted);
        var reconnectCount = commands.Count(c => c.ErrorCode is "REPLAY_GAP" or "SESSION_MISMATCH" or "INVALID_RECONNECT_CURSOR" or "STALE_STATE")
            + events.Count(e => e.EventType.Contains("reconnect", StringComparison.OrdinalIgnoreCase)
                || e.EventType.Contains("replay", StringComparison.OrdinalIgnoreCase)
                || e.EventType.Contains("sync", StringComparison.OrdinalIgnoreCase));

        var du = round.DoubleUpSession;
        var doubleUpChain = new AdminRoundDoubleUpChainDto(
            EnteredDoubleUp: round.EnteredDoubleUp,
            IsTerminal: du?.IsTerminal ?? false,
            TerminalOutcome: du?.TerminalOutcome?.ToString(),
            CurrentRoundIndex: du?.CurrentRoundIndex ?? 0,
            SwitchCountInRound: du?.SwitchCountInRound ?? 0,
            LuckyHitCount: du?.LuckyHitCount ?? 0,
            IsNoLoseActive: du?.IsNoLoseActive ?? false,
            CurrentAmount: du is not null ? du.CurrentAmount : round.WinAmount,
            BoardBetAmount: du is not null ? du.BetAmount : 0m,
            CashoutCredits: du?.CashoutCredits ?? 0,
            TakeHalfCount: takeHalfPostings.Length,
            TakeHalfPostings: takeHalfPostings);

        bool? replayMatches = null;
        string? replayError = null;
        if (round.IsCompleted && round.OutstandingAward == 0m && round.CleanRoomState is { } state)
        {
            try
            {
                var initial = FiveCardDrawState.Create(
                    state.SeedToken,
                    state.Deck,
                    FiveCardDrawEngine.ParseCards(round.InitialCards.Select(card => card.Code)));
                var held = FiveCardDrawEngine.Reduce(initial, new RoundAction(RoundActionKind.SetHoldMask, HoldMask: state.Held));
                var replayed = FiveCardDrawEngine.Reduce(held, new RoundAction(RoundActionKind.Draw));
                replayMatches = replayed.Hand.Select(card => card.ToLegacyPokerCard().Code)
                    .SequenceEqual(round.FinalCards.Select(card => card.Code), StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception error)
            {
                replayError = error.Message;
            }
        }

        return new AdminRoundInspectorDto(
            round.RoundId,
            round.MachineId,
            machine?.Name ?? $"Machine {round.MachineId}",
            round.UserId,
            user?.Username ?? round.UserId.ToString("N"),
            round.RulesVersion,
            profile.Version,
            GetDeployedSha(),
            round.BetAmount,
            round.HandRank,
            round.WinAmount,
            round.OriginalWinAmount,
            round.JackpotWinAmount,
            round.SettledAmount,
            round.OutstandingAward,
            round.IsCompleted,
            round.IsPayoutSettled,
            round.EnteredDoubleUp,
            round.TakeHalfUsed,
            round.LastTakeHalfStep,
            round.DrawAttempts,
            round.CreatedUtc,
            round.InitialCards.ToArray(),
            round.FinalCards.ToArray(),
            totalDebits,
            totalAwards,
            postings,
            commands,
            events,
            retryCount,
            reconnectCount,
            doubleUpChain,
            replayMatches,
            replayError,
            ReplayNote);
    }

    public async Task<AdminRoundReplayDto> ReplayRecordedRoundAsync(Guid roundId, CancellationToken ct = default)
    {
        var round = await accounts.GetRoundAsync(roundId) ?? throw new KeyNotFoundException("Round not found");
        if (!round.IsCompleted || round.OutstandingAward > 0m || round.CleanRoomState is not { } state)
            throw new InvalidOperationException("Only completed, settled hands can be replayed");
        var inspector = await GetRoundInspectorAsync(roundId, ct);
        if (inspector.ReplayMatchesRecordedFacts is null)
            throw new InvalidOperationException(inspector.ReplayError ?? "Round replay could not be verified from recorded facts");
        return new AdminRoundReplayDto(
            round.RoundId,
            round.MachineId,
            round.RulesVersion,
            round.BetAmount,
            round.OriginalWinAmount,
            round.SettledAmount,
            round.JackpotWinAmount,
            round.InitialCards.ToArray(),
            round.FinalCards.ToArray(),
            inspector.ReplayMatchesRecordedFacts.Value,
            true,
            ReplayNote);
    }

    public async Task<AdminQaActionResultDto> RunQaActionAsync(Guid actorId, AdminQaActionRequest request, CancellationToken ct = default)
    {
        if (!request.Confirmed)
            throw new ArgumentException("QA actions require explicit confirmation.");
        var reason = AgentOperationsRegistry.SanitizeText(request.Reason, 240);
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("An audit reason is required for QA actions.");
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        var executedUtc = DateTime.UtcNow;

        switch (action)
        {
            case "temporary_reset":
            {
                if (request.MachineId is not int machineId || machineId <= 0)
                    throw new ArgumentException("machineId is required for temporary_reset.");
                await adminService.ForceResetMachineAsync(actorId, machineId, ct);
                var overview = (await GetMachineOverviewsAsync(ct)).FirstOrDefault(m => m.MachineId == machineId);
                return new AdminQaActionResultDto(action, "succeeded", $"Machine {machineId} temporarily reset.", machineId, null, null, null, overview, executedUtc);
            }
            case "simulated_credit_seed":
            {
                if (request.TargetUserId is not Guid targetUserId || targetUserId == Guid.Empty)
                    throw new ArgumentException("targetUserId is required for simulated_credit_seed.");
                if (request.Amount is not decimal amount || amount <= 0m || amount > 1_000_000m || amount != decimal.Round(amount, 0))
                    throw new ArgumentException("QA simulated credit amount must be a whole number between 1 and 1,000,000.");
                var balance = await accounts.ExecuteAtomicallyAsync(async () =>
                {
                    _ = await accounts.GetUserByIdAsync(targetUserId) ?? throw new KeyNotFoundException("Target user not found");
                    var profile = await accounts.GetProfileAsync(targetUserId) ?? throw new KeyNotFoundException("Target user profile not found");
                    profile.WalletBalance += amount;
                    await accounts.UpdateProfileAsync(profile);
                    await accounts.AddWalletLedgerEntryAsync(new WalletLedgerEntry
                    {
                        UserId = targetUserId,
                        Amount = amount,
                        BalanceAfter = profile.WalletBalance,
                        Type = "QaSimulatedCreditSeed",
                        Reference = $"qa-seed:{request.MachineId?.ToString() ?? "0"}:{Guid.NewGuid():N}",
                        CreatedUtc = executedUtc
                    });
                    return profile.WalletBalance;
                }, ct);
                var overview = request.MachineId is int mid
                    ? (await GetMachineOverviewsAsync(ct)).FirstOrDefault(m => m.MachineId == mid)
                    : null;
                return new AdminQaActionResultDto(action, "succeeded", $"Seeded {amount:N0} simulated QA credits to wallet.", request.MachineId, targetUserId, amount, balance, overview, executedUtc);
            }
            case "cabinet_disable":
            case "cabinet_enable":
            {
                if (request.MachineId is not int machineId || machineId <= 0)
                    throw new ArgumentException("machineId is required for cabinet availability changes.");
                var isOpen = action == "cabinet_enable";
                await accounts.ExecuteAtomicallyAsync(async () =>
                {
                    var machine = await accounts.GetMachineAsync(machineId) ?? throw new KeyNotFoundException("Machine not found");
                    machine.IsOpen = isOpen;
                    await accounts.UpdateMachineAsync(machine);
                    return true;
                }, ct);
                var overview = (await GetMachineOverviewsAsync(ct)).FirstOrDefault(m => m.MachineId == machineId);
                return new AdminQaActionResultDto(action, "succeeded", isOpen ? $"Cabinet {machineId} enabled." : $"Cabinet {machineId} disabled.", machineId, null, null, null, overview, executedUtc);
            }
            default:
                throw new ArgumentException($"Unsupported QA action '{request.Action}'.");
        }
    }

    public static string GetDeployedSha()
        => Environment.GetEnvironmentVariable("RENDER_GIT_COMMIT")
            ?? Environment.GetEnvironmentVariable("LUCKY5_GIT_SHA")
            ?? Environment.GetEnvironmentVariable("GITHUB_SHA")
            ?? "unknown";

    private static AdminRoundPostingDto ToPosting(WalletLedgerEntry entry)
        => new(entry.CreatedUtc, entry.Type, entry.Amount, entry.BalanceAfter, entry.Reference);

    private static string ReadErrorCode(string resultJson)
    {
        if (string.IsNullOrWhiteSpace(resultJson)) return string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (!prop.Name.Equals("error", StringComparison.OrdinalIgnoreCase) || prop.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var inner in prop.Value.EnumerateObject())
                {
                    if (inner.Name.Equals("code", StringComparison.OrdinalIgnoreCase))
                        return inner.Value.GetString() ?? string.Empty;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed legacy result JSON.
        }
        return string.Empty;
    }
}
