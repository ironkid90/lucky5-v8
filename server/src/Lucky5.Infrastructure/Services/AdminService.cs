namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Requests;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Microsoft.Extensions.Configuration;
using Lucky5.Application.Interfaces;
using Lucky5.Infrastructure.Data.Repositories;
using Lucky5.Infrastructure.Persistence;
using PersistenceCoordinator = Lucky5.Infrastructure.Persistence.IPersistentStateCoordinator;
using PersistenceStore = Lucky5.Infrastructure.Persistence.IPersistentStateStore;

public sealed class AdminService(InMemoryDataStore store, PersistenceStore? persistentStateStore = null,
    PersistenceCoordinator? persistentStateCoordinator = null, IDataStore? persistence = null, IGameService? game = null,
    IConfiguration? configuration = null) : IAdminService
{
    private readonly IDataStore accounts = persistence ?? new InMemoryDataStoreAdapter(store);
    private IGameService Gameplay => game ?? new GameService(accounts, new DefaultEntropyGenerator());
    private int ObservedRtpMinimumSampleSize => configuration?.GetValue<int?>("Game:MinimumObservedRtpSampleSize")
        ?? EngineConfig.Default.MinimumObservedRtpSampleSize;

    internal static string ObservedRtpConfidenceStatus(int sampleSize, int minimumSampleSize)
        => sampleSize <= 0 ? "no-sample"
            : sampleSize < minimumSampleSize ? "insufficient-sample"
            : "minimum-sample-met";

    public async Task<AdminDashboardDto> GetDashboardAsync(CancellationToken cancellationToken)
    {
        var users = await accounts.ListUsersAsync();
        var machines = await accounts.GetMachinesAsync();
        var sessions = await accounts.GetAllMachineSessionsAsync();
        var rounds = await accounts.ListRoundsAsync();
        var data = new List<MachineLedgerState>();
        foreach (var machine in machines)
            data.Add(await accounts.GetOrInitializeMachineLedgerAsync(machine.Id));
        decimal totalWalletBalance = 0m;
        foreach (var user in users)
            totalWalletBalance += (await accounts.GetProfileAsync(user.Id))?.WalletBalance ?? 0m;
        var now = DateTime.UtcNow;
        var totalCapitalIn = data.Sum(ledger => ledger.CapitalIn);
        var totalCapitalOut = data.Sum(ledger => ledger.CapitalOut);
        var observedRtpSampleSize = data.Sum(ledger => ledger.RoundCount);
        var observedRtpMinimumSampleSize = ObservedRtpMinimumSampleSize;

        return new AdminDashboardDto(
            UserCount: users.Count,
            PlayerCount: users.Count(user => user.Role.Equals("player", StringComparison.OrdinalIgnoreCase)),
            AdminCount: users.Count(user => user.Role.Equals("admin", StringComparison.OrdinalIgnoreCase)),
            TotalWalletBalance: totalWalletBalance,
            TotalMachineCredits: sessions.Sum(session => session.MachineCredits),
            MachineCount: machines.Count,
            OpenMachineCount: machines.Count(machine => machine.IsOpen),
            ClosedMachineCount: machines.Count(machine => !machine.IsOpen),
            ActiveMachineSessions: sessions.Count(session => session.MachineCredits > 0m || session.ReservedStake > 0m || session.IsMachineClosed),
            RecoverableRounds: rounds.Count(IsRoundRecoverable),
            CabinetDeviceCount: store.CabinetDevices.Count,
            ActiveCabinetDeviceSessions: store.CabinetDeviceSessions.Values.Count(session => session.IsActive(now)),
            RevokedCabinetDeviceCount: store.CabinetDevices.Values.Count(device => device.IsRevoked),
            TotalCapitalIn: totalCapitalIn,
            TotalCapitalOut: totalCapitalOut,
            ObservedRtp: totalCapitalIn <= 0m ? 0m : decimal.Round(totalCapitalOut / totalCapitalIn, 4),
            ObservedRtpSampleSize: observedRtpSampleSize,
            ObservedRtpMinimumSampleSize: observedRtpMinimumSampleSize,
            ObservedRtpConfidenceStatus: ObservedRtpConfidenceStatus(observedRtpSampleSize, observedRtpMinimumSampleSize),
            ObservedRtpSufficientSample: observedRtpSampleSize > 0 && observedRtpSampleSize >= observedRtpMinimumSampleSize);
    }

    public Task<AdminUserDto> CreateUserAsync(Guid adminId, AdminCreateUserRequest req, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            var username = req.Username.Trim();
            if (await accounts.GetUserByUsernameAsync(username) is not null)
                throw new InvalidOperationException("Username already exists");
            var role = NormalizeRole(req.Role);
            if (role == "agent") throw new InvalidOperationException("Create agent accounts from the Agents page");
            var user = new User
            {
                Username = username, PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.Password),
                PhoneNumber = req.PhoneNumber.Trim(), FullName = req.FullName?.Trim() ?? username,
                Email = req.Email?.Trim() ?? string.Empty, Role = role, AgentId = req.AgentId, IsOtpVerified = true
            };
            await ValidateAssignmentAsync(user, req.AgentId);
            await accounts.CreateUserAsync(user);
            await accounts.CreateProfileAsync(new MemberProfile
            {
                UserId = user.Id, Username = username, DisplayName = username, Email = user.Email,
                PhoneNumber = user.PhoneNumber, FullName = user.FullName, AgentId = req.AgentId,
                GeneratedID = user.GeneratedID
            });
            return await ProjectUserAsync(user);
        }, ct);

    public Task<AdminUserDto> UpdateUserAsync(Guid adminId, AdminUpdateUserRequest req, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            var user = await RequireUserAsync(req.UserId);
            var profile = await accounts.GetProfileAsync(user.Id) ?? throw new KeyNotFoundException("User profile not found");
            if (!string.IsNullOrWhiteSpace(req.Password))
                user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(req.Password);
            if (req.PhoneNumber is not null) user.PhoneNumber = profile.PhoneNumber = req.PhoneNumber.Trim();
            if (req.FullName is not null) user.FullName = profile.FullName = req.FullName.Trim();
            if (req.Email is not null) user.Email = profile.Email = req.Email.Trim();
            if (req.Role is not null) await ApplyRoleAsync(user, adminId, req.Role);
            if (req.AgentId.HasValue)
            {
                await ValidateAssignmentAsync(user, req.AgentId);
                user.AgentId = profile.AgentId = req.AgentId;
            }
            await accounts.UpdateUserAsync(user);
            await accounts.UpdateProfileAsync(profile);
            return await ProjectUserAsync(user);
        }, ct);

    public Task<AdminUserDto> SetUserRoleAsync(Guid adminId, Guid userId, string role, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            var user = await RequireUserAsync(userId);
            await ApplyRoleAsync(user, adminId, role);
            await accounts.UpdateUserAsync(user);
            return await ProjectUserAsync(user);
        }, ct);

    public Task<AdminUserDto> BulkAssignAgentAsync(Guid adminId, BulkAssignAgentRequest req, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            var targets = new List<(User User, MemberProfile Profile)>();
            foreach (var id in req.UserIds.Distinct())
            {
                var user = await RequireUserAsync(id);
                await ValidateAssignmentAsync(user, req.AgentId);
                var profile = await accounts.GetProfileAsync(id) ?? throw new KeyNotFoundException("User profile not found");
                targets.Add((user, profile));
            }
            if (targets.Count == 0) throw new InvalidOperationException("Select at least one player");
            foreach (var (user, profile) in targets)
            {
                user.AgentId = profile.AgentId = req.AgentId;
                await accounts.UpdateUserAsync(user);
                await accounts.UpdateProfileAsync(profile);
            }
            return await ProjectUserAsync(targets[^1].User);
        }, ct);

    public async Task<IReadOnlyList<AgentSummaryDto>> GetAgentsSummaryAsync(CancellationToken ct)
    {
        var list = new List<AgentSummaryDto>();
        foreach (var agent in (await accounts.GetAgentsAsync()).OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase))
        {
            var count = (await accounts.GetProfilesByAgentAsync(agent.Id)).Count(row => row.UserId != agent.UserId);
            list.Add(new AgentSummaryDto(agent.Id, agent.Name, agent.Code, agent.PhoneNumber, agent.IsActive, agent.CreditPool, count));
        }
        return list;
    }

    public async Task<IReadOnlyList<AdminUserDto>> ListUsersAsync(CancellationToken ct)
        => await SearchUsersAsync(string.Empty, ct);

    public async Task<IReadOnlyList<AdminUserDto>> SearchUsersAsync(string query, CancellationToken ct)
    {
        var text = query.Trim();
        var results = new List<AdminUserDto>();
        foreach (var user in (await accounts.ListUsersAsync()).OrderBy(user => user.Username, StringComparer.OrdinalIgnoreCase))
        {
            var dto = await ProjectUserAsync(user);
            if (dto.Username.Contains(text, StringComparison.OrdinalIgnoreCase)
                || dto.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase)
                || dto.PhoneNumber.Contains(text, StringComparison.OrdinalIgnoreCase))
                results.Add(dto);
        }
        return results;
    }

    public async Task<AdminUserDto> GetUserAsync(Guid userId, CancellationToken ct)
        => await ProjectUserAsync(await RequireUserAsync(userId));

    private async Task<User> RequireUserAsync(Guid userId)
        => await accounts.GetUserByIdAsync(userId) ?? throw new KeyNotFoundException("User not found");

    private async Task ValidateAssignmentAsync(User user, int? agentId)
    {
        if (agentId.HasValue && (!user.Role.Equals("player", StringComparison.OrdinalIgnoreCase)
            || await accounts.GetAgentByIdAsync(agentId.Value) is not { IsActive: true }))
            throw new InvalidOperationException("An active agent can be assigned only to a player");
    }

    private async Task ApplyRoleAsync(User user, Guid adminId, string value)
    {
        var role = NormalizeRole(value);
        if (user.Id == adminId && role != "admin") throw new InvalidOperationException("You cannot remove your own admin role");
        if (role == "agent" && await accounts.GetAgentByUserIdAsync(user.Id) is null)
            throw new InvalidOperationException("This user has no linked agent account");
        user.Role = role;
    }

    private static string NormalizeRole(string value)
        => value.Trim().ToLowerInvariant() is "player" or "agent" or "admin" or "auditor" or "tester" ? value.Trim().ToLowerInvariant()
            : throw new ArgumentException("Unknown role");

    private async Task<AdminUserDto> ProjectUserAsync(User user)
    {
        var profile = await accounts.GetProfileAsync(user.Id);
        var agentId = profile?.AgentId ?? user.AgentId;
        var agent = agentId is int id ? await accounts.GetAgentByIdAsync(id) : null;
        return new AdminUserDto(user.Id, user.Username, profile?.DisplayName ?? user.Username, user.PhoneNumber,
            profile?.WalletBalance ?? 0m, user.Role, user.CreatedUtc, profile?.LastSeenUtc ?? user.CreatedUtc,
            user.Email, user.FullName, agentId, agent?.Name, user.IsActive);
    }

    public Task<AdminUserDetailDto> GetUserDetailAsync(Guid userId, CancellationToken cancellationToken)
        => accounts.ExecuteAtomicallyAsync(async () =>
    {
        var user = await RequireUserAsync(userId);
        var profile = await accounts.GetProfileAsync(userId);
        var ledger = await accounts.GetWalletLedgerEntriesAsync(userId);
        var machines = (await accounts.GetMachinesAsync()).ToDictionary(machine => machine.Id, machine => machine.Name);
        var sessions = (await accounts.GetAllMachineSessionsAsync()).Where(session => session.UserId == userId).ToArray();
        var activeRounds = (await accounts.ListRoundsAsync(userId)).Where(IsRoundRecoverable).ToArray();
        var amountsByType = ledger.ToLookup(entry => entry.Type, entry => entry.Amount);
        var reconciliation = new AdminMachineCreditReconciliationDto(
            CashIn: -amountsByType["MachineCashIn"].Sum(),
            CashOut: amountsByType["MachineCashOut"].Sum(),
            DealWagers: -amountsByType["Bet"].Sum(),
            DrawAntes: -amountsByType["DrawBet"].Sum(),
            SettledAwards: amountsByType["Cashout"].Sum() + amountsByType["TakeHalf"].Sum() + amountsByType["DoubleUpCashout"].Sum(),
            AvailableCredits: sessions.Sum(session => session.MachineCredits),
            ReservedStake: sessions.Sum(session => session.ReservedStake),
            PendingAwards: activeRounds.Sum(round => round.OutstandingAward));

        return new AdminUserDetailDto(
            User: await ProjectUserAsync(user),
            Email: profile?.Email ?? user.Email,
            FullName: profile?.FullName ?? user.FullName,
            Credit: profile?.Credit ?? 0m,
            AgentId: profile?.AgentId ?? user.AgentId,
            GeneratedId: string.IsNullOrWhiteSpace(profile?.GeneratedID) ? user.GeneratedID : profile!.GeneratedID,
            MinimumOut: profile?.MinimumOut ?? 0m,
            BonusDate: profile?.BonusDate,
            BonusRechargeCount: profile?.BonusRechargeCount ?? 0,
            SessionNetLoss: profile?.SessionNetLoss ?? 0m,
            TotalWins: profile?.TotalWins ?? 0,
            RecentLedger: ledger.Take(25).Select(ToWalletLedgerDto).ToArray(),
            Sessions: sessions.OrderByDescending(session => session.LastUpdatedUtc)
                .Select(session => ToAdminUserSessionDto(session, machines.GetValueOrDefault(session.MachineId, ""))).ToArray(),
            ActiveRounds: activeRounds.OrderByDescending(round => round.CreatedUtc)
                .Select(round => ToAdminActiveRoundDto(round, machines.GetValueOrDefault(round.MachineId, ""), user.Username)).ToArray(),
            MachineCreditReconciliation: reconciliation);
    }, cancellationToken);

    public async Task<IReadOnlyList<AdminMachineDto>> ListMachinesAsync(CancellationToken cancellationToken)
    {
        var machines = await accounts.GetMachinesAsync();
        var sessions = await accounts.GetAllMachineSessionsAsync();
        var rounds = (await accounts.ListRoundsAsync()).Where(IsRoundRecoverable).ToLookup(round => round.MachineId);
        var usernames = (await accounts.ListUsersAsync()).ToDictionary(user => user.Id, user => user.Username);
        var results = new List<AdminMachineDto>();
        foreach (var machine in machines.OrderBy(machine => machine.Id))
        {
            var ledger = await accounts.GetOrInitializeMachineLedgerAsync(machine.Id);
            results.Add(ToAdminMachineDto(machine, ledger, sessions, rounds[machine.Id], usernames));
        }
        return results;
    }

    public async Task<AdminMachineDto> GetMachineAsync(int machineId, CancellationToken cancellationToken)
        => (await GetMachineDetailAsync(machineId, cancellationToken)).Machine;

    public async Task<AdminMachineDetailDto> GetMachineDetailAsync(int machineId, CancellationToken cancellationToken)
    {
        var machine = await accounts.GetMachineAsync(machineId) ?? throw new KeyNotFoundException("Machine not found");
        var ledger = await accounts.GetOrInitializeMachineLedgerAsync(machineId);
        var sessions = await accounts.GetAllMachineSessionsAsync();
        var usernames = (await accounts.ListUsersAsync()).ToDictionary(user => user.Id, user => user.Username);
        var rounds = (await accounts.ListRoundsAsync())
            .Where(round => round.MachineId == machineId && IsRoundRecoverable(round))
            .OrderByDescending(round => round.CreatedUtc).ToArray();
        var activeRounds = rounds.Select(round => ToAdminActiveRoundDto(round, machine.Name,
            usernames.GetValueOrDefault(round.UserId, round.UserId.ToString("N")))).ToArray();
        var cabinetDevices = store.CabinetDevices.Values
            .Where(device => device.MachineId == machineId)
            .OrderBy(device => device.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(ToCabinetDeviceDto)
            .ToArray();

        var detail = new AdminMachineDetailDto(
            Machine: ToAdminMachineDto(machine, ledger, sessions, rounds, usernames),
            DoorState: ledger.DoorState.ToString(),
            Active: ledger.Active,
            Ready: ledger.Ready,
            CapitalIn: ledger.CapitalIn,
            CapitalOut: ledger.CapitalOut,
            BaseCapitalOut: ledger.BaseCapitalOut,
            JackpotCapitalOut: ledger.JackpotCapitalOut,
            DoubleUpCapitalOut: ledger.DoubleUpCapitalOut,
            MachineAmount: ledger.MachineAmount,
            CurrentUserAmount: ledger.CurrentUserAmount,
            OpenAmount: ledger.OpenAmount,
            Profit: ledger.Profit,
            ActiveRounds: activeRounds,
            CabinetDevices: cabinetDevices);

        return detail;
    }

    public Task<AdminMachineDto> ResetMachineAsync(Guid adminId, int machineId, CancellationToken ct)
        => ResetMachineCoreAsync(adminId, machineId, force: false, ct);

    public Task<AdminMachineDto> ForceResetMachineAsync(Guid adminId, int machineId, CancellationToken ct)
        => ResetMachineCoreAsync(adminId, machineId, force: true, ct);

    private async Task<AdminMachineDto> ResetMachineCoreAsync(Guid adminId, int machineId, bool force, CancellationToken ct)
    {
        await accounts.ExecuteAtomicallyAsync(async () =>
        {
            if (await accounts.GetMachineAsync(machineId) is null) throw new KeyNotFoundException("Machine not found");
            var rounds = (await accounts.ListRoundsAsync()).Where(round => round.MachineId == machineId && IsRoundRecoverable(round)).ToArray();
            if (!force && rounds.Length > 0)
                throw new InvalidOperationException("Cannot reset machine with active rounds");
            var sessions = (await accounts.GetAllMachineSessionsAsync()).Where(session => session.MachineId == machineId).ToArray();
            var owners = sessions.Select(session => session.UserId).Concat(rounds.Select(round => round.UserId)).Distinct();
            foreach (var owner in owners)
            {
                await Gameplay.CashOutAsync(owner, machineId, ct, bypassRules: true);
                if (await accounts.GetMachineSessionAsync(owner, machineId) is { } session)
                {
                    session.CounterplayScore = 0;
                    await accounts.UpdateMachineSessionAsync(session);
                }
            }
            if (await accounts.GetSeatAsync(machineId) is { } seat)
                await accounts.RemoveSeatAsync(seat);
            var ledger = await accounts.GetOrInitializeMachineLedgerAsync(machineId);
            var cfg = EngineConfig.Default;
            ledger.CapitalIn = 0;
            ledger.CapitalOut = 0;
            ledger.BaseCapitalOut = 0;
            ledger.JackpotCapitalOut = 0;
            ledger.DoubleUpCapitalOut = 0;
            ledger.RoundCount = 0;
            ledger.TargetRtp = cfg.TargetRtp;
            ledger.LastDistributionMode = DistributionMode.Neutral;
            ledger.LastRoundUtc = DateTime.UtcNow;
            ledger.LastPayoutScale = cfg.DefaultPayoutScale;
            ledger.ConsecutiveLosses = 0;
            ledger.RoundsSinceMediumWin = 0;
            ledger.CooldownRoundsRemaining = 0;
            ledger.NetSinceLastClose = 0;
            ledger.LastCloseRoundNumber = 0;
            ledger.LastWinChannel = WinChannel.None;
            ledger.RoundsSinceLucky5Hit = 0;
            ledger.JackpotFullHouse = cfg.JackpotFullHouseStart;
            ledger.JackpotFullHouseRank = 14;
            ledger.JackpotFourOfAKindA = cfg.JackpotFourOfAKindStart;
            ledger.JackpotFourOfAKindB = cfg.JackpotFourOfAKindStart;
            ledger.ActiveFourOfAKindSlot = 0;
            ledger.JackpotStraightFlush = cfg.JackpotStraightFlushStart;
            ledger.JackpotKent = cfg.JackpotKentStart;
            ledger.KentStreak = 0;


            await accounts.UpdateMachineLedgerAsync(ledger);
            await accounts.AddWalletLedgerEntryAsync(new WalletLedgerEntry
            {
                UserId = adminId, Type = force ? "AdminForceReset" : "AdminMachineReset",
                Reference = $"machine:{machineId}:reset", BalanceAfter = (await accounts.GetProfileAsync(adminId))?.WalletBalance ?? 0m
            });
            return true;
        }, ct);
        PersistStateSafe(ct);
        return await GetMachineAsync(machineId, ct);
    }

    public async Task<AdminUserDto> ForceEndSessionAsync(Guid adminId, Guid userId, int machineId, CancellationToken ct)
    {
        await accounts.ExecuteAtomicallyAsync(async () =>
        {
            await RequireUserAsync(userId);
            if (await accounts.GetMachineSessionAsync(userId, machineId) is not null)
                await Gameplay.CashOutAsync(userId, machineId, ct, bypassRules: true);
            if (await accounts.GetSeatAsync(machineId) is { } seat && seat.UserId == userId)
                await accounts.RemoveSeatAsync(seat);
            return true;
        }, ct);
        PersistStateSafe(ct);
        return await GetUserAsync(userId, ct);
    }

    public Task<DoorState> SetDoorStateAsync(int machineId, DoorState doorState, CancellationToken ct)
        => accounts.ExecuteAtomicallyAsync(async () =>
        {
            if (await accounts.GetMachineAsync(machineId) is null) throw new KeyNotFoundException("Machine not found");
            var ledger = await accounts.GetOrInitializeMachineLedgerAsync(machineId);
            ledger.DoorState = doorState;
            await accounts.UpdateMachineLedgerAsync(ledger);
            PersistStateSafe(ct);
            return doorState;
        }, ct);

    private static AdminUserSessionDto ToAdminUserSessionDto(MachineSessionState session, string machineName)
    {
        return new AdminUserSessionDto(
            session.SessionId,
            session.MachineId,
            machineName,
            session.MachineCredits,
            session.TotalCashIn,
            session.IsMachineClosed,
            session.CounterplayScore,
            session.CreatedUtc,
            session.LastUpdatedUtc);
    }

    private static AdminActiveRoundDto ToAdminActiveRoundDto(GameRound round, string machineName, string username)
    {
        var phase = round.DoubleUpSession is not null && !round.DoubleUpSession.IsTerminal
            ? "DoubleUp"
            : round.IsCompleted
                ? "Drawn"
                : "Dealt";
        var ageSeconds = Math.Max(0, (int)(DateTime.UtcNow - round.CreatedUtc).TotalSeconds);

        return new AdminActiveRoundDto(
            round.RoundId,
            round.UserId,
            username,
            round.MachineId,
            machineName,
            round.BetAmount,
            phase,
            round.HandRank,
            round.WinAmount,
            round.IsCompleted,
            round.IsPayoutSettled,
            round.EnteredDoubleUp,
            round.CreatedUtc,
            ageSeconds);
    }

    private static WalletLedgerEntryDto ToWalletLedgerDto(WalletLedgerEntry row)
        => new(row.Id, row.Amount, row.BalanceAfter, row.Type, row.Reference, row.CreatedUtc);

    private CabinetDeviceDto ToCabinetDeviceDto(CabinetDevice device)
    {
        var machineName = store.Machines.TryGetValue(device.MachineId, out var machine) ? machine.Name : string.Empty;
        var now = DateTime.UtcNow;
        var activeSessionCount = store.CabinetDeviceSessions.Values.Count(session => session.DeviceId == device.Id && session.IsActive(now));
        return new CabinetDeviceDto(
            device.Id,
            device.MachineId,
            machineName,
            device.DisplayName,
            device.SerialNumber,
            device.SecretFingerprint,
            device.CreatedUtc,
            device.CreatedByAdminId,
            device.LastAuthenticatedUtc,
            device.LastSeenUtc,
            device.LastFirmwareVersion,
            device.LastClientVersion,
            device.IsRevoked,
            device.RevokedUtc,
            device.RevokedByAdminId,
            device.RevocationReason,
            activeSessionCount);
    }

    private AdminMachineDto ToAdminMachineDto(Machine machine, MachineLedgerState ledger,
        IEnumerable<MachineSessionState> allSessions, IEnumerable<GameRound> rounds, IReadOnlyDictionary<Guid, string> usernames)
    {
        var cfg = EngineConfig.Default;
        var observedRtpSampleSize = ledger?.RoundCount ?? 0;
        var observedRtpMinimumSampleSize = ObservedRtpMinimumSampleSize;
        var sessions = allSessions
            .Where(s => s.MachineId == machine.Id)
            .OrderByDescending(s => s.LastUpdatedUtc)
            .Select(s => new AdminMachineSessionDto(
                s.SessionId,
                s.UserId,
                usernames.GetValueOrDefault(s.UserId, s.UserId.ToString("N")),
                s.MachineCredits,
                s.TotalCashIn,
                s.IsMachineClosed,
                s.CounterplayScore,
                s.LastUpdatedUtc))
            .ToArray();
        var baseRtp = ledger is null || ledger.CapitalIn <= 0m ? 0m : decimal.Round(ledger.BaseCapitalOut / ledger.CapitalIn, 4);
        var activeRounds = rounds.Count();
        var activePlayers = rounds.Select(round => round.UserId).Distinct().Count();
        return new AdminMachineDto(
            machine.Id,
            machine.Name,
            machine.IsOpen,
            machine.MinBet,
            machine.MaxBet,
            ledger?.ObservedRtp ?? 0m,
            ledger?.TargetRtp ?? cfg.TargetRtp,
            baseRtp,
            ledger?.LastDistributionMode.ToString() ?? "Neutral",
            ledger?.LastPayoutScale ?? 0m,
            ledger?.RoundCount ?? 0,
            ledger?.ConsecutiveLosses ?? 0,
            ledger?.RoundsSinceMediumWin ?? 0,
            ledger?.CooldownRoundsRemaining ?? 0,
            ledger?.NetSinceLastClose ?? 0m,
            ledger?.RoundsSinceLucky5Hit ?? 0,
            ledger?.LastRoundUtc ?? DateTime.UtcNow,
            ledger?.JackpotFullHouse ?? cfg.JackpotFullHouseStart,
            ledger?.JackpotFullHouseRank ?? 14,
            ledger?.JackpotFourOfAKindA ?? cfg.JackpotFourOfAKindStart,
            ledger?.JackpotFourOfAKindB ?? cfg.JackpotFourOfAKindStart,
            ledger?.ActiveFourOfAKindSlot ?? 0,
            ledger?.JackpotStraightFlush ?? cfg.JackpotStraightFlushStart,
            activeRounds,
            activePlayers,
            sessions,
            observedRtpMinimumSampleSize,
            ObservedRtpConfidenceStatus(observedRtpSampleSize, observedRtpMinimumSampleSize),
            observedRtpSampleSize > 0 && observedRtpSampleSize >= observedRtpMinimumSampleSize);
    }

    private static bool IsRoundRecoverable(GameRound round)
        => !round.IsCompleted || round.OutstandingAward > 0m;

    private void PersistStateSafe(CancellationToken cancellationToken)
    {
        if (persistentStateCoordinator is null || persistentStateStore is null) return;
        try
        {
            var snapshot = persistentStateCoordinator.CaptureAsync(cancellationToken).GetAwaiter().GetResult();
            persistentStateStore.SaveAsync(snapshot, cancellationToken).GetAwaiter().GetResult();
        }
        catch
        {
            // Best-effort persistence only.
        }
    }
}
