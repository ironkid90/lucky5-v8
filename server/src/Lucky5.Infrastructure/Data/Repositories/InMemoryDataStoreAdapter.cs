using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lucky5.Domain.Entities;
using Lucky5.Application.Interfaces;
using Lucky5.Infrastructure.Services;

namespace Lucky5.Infrastructure.Data.Repositories;

/// <summary>
/// Adapter to make the existing InMemoryDataStore implement the new IDataStore interface,
/// allowing the application to run without a real database configured.
/// </summary>
public class InMemoryDataStoreAdapter : IDataStore
{
    private readonly InMemoryDataStore _store;

    // Expose the inner store for services that need direct enumeration (AgentService.GetUsersByAgentAsync)
    public InMemoryDataStore InnerStore => _store;

    public InMemoryDataStoreAdapter(InMemoryDataStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public Task<IReadOnlyList<User>> ListUsersAsync()
        => Task.FromResult<IReadOnlyList<User>>(_store.Users.Values.ToArray());

    public Task<IReadOnlyList<GameRound>> ListRoundsAsync(Guid? userId = null)
        => Task.FromResult<IReadOnlyList<GameRound>>(_store.ActiveRounds.Values
            .Where(round => !userId.HasValue || round.UserId == userId).ToArray());

    public Task<User?> GetUserByUsernameAsync(string username)
    {
        var user = _store.Users.Values.FirstOrDefault(u => 
            u.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(user);
    }

    public Task<User?> GetUserByIdAsync(Guid userId)
    {
        _store.Users.TryGetValue(userId, out var user);
        return Task.FromResult(user);
    }

    public Task CreateUserAsync(User user)
    {
        _store.Users[user.Id] = user;
        _store.Profiles[user.Id] = user;
        return Task.CompletedTask;
    }

    public Task UpdateUserAsync(User user)
    {
        _store.Users[user.Id] = user;
        _store.Profiles[user.Id] = user;
        return Task.CompletedTask;
    }

    public Task<MemberProfile?> GetProfileAsync(Guid userId)
    {
        _store.MemberProfiles.TryGetValue(userId, out var profile);
        return Task.FromResult(profile);
    }

    public Task CreateProfileAsync(MemberProfile profile)
    {
        _store.MemberProfiles[profile.UserId] = profile;
        return Task.CompletedTask;
    }

    public Task UpdateProfileAsync(MemberProfile profile)
    {
        _store.MemberProfiles[profile.UserId] = profile;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WalletLedgerEntry>> GetWalletLedgerEntriesAsync(Guid userId)
    {
        var entries = _store.Ledger
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.CreatedUtc)
            .ToList();
        return Task.FromResult<IReadOnlyList<WalletLedgerEntry>>(entries);
    }

    public Task<IReadOnlyList<OperatorCreditReceipt>> ListOperatorCreditsAsync(int agentId, int limit, OperatorCreditQuery filter)
        => Task.FromResult<IReadOnlyList<OperatorCreditReceipt>>(filter.Apply(_store.OperatorCredits.Values.AsQueryable(), agentId).Take(limit).ToArray());

    public Task<OperatorPoolReconciliation> ReconcileOperatorPoolAsync(int agentId, DateTime from, DateTime until)
    {
        var receipts = _store.OperatorCredits.Values.Where(row => row.AgentId == agentId)
            .OrderBy(row => row.CreatedUtc).ToArray();
        var first = receipts.FirstOrDefault();
        var initial = first is null ? _store.Agents[agentId].CreditPool : first.PoolBalance - first.PoolDelta;
        var opening = receipts.LastOrDefault(row => row.CreatedUtc < from)?.PoolBalance ?? initial;
        var closing = receipts.LastOrDefault(row => row.CreatedUtc < until)?.PoolBalance ?? opening;
        var period = receipts.Where(row => row.CreatedUtc >= from && row.CreatedUtc < until).ToArray();
        return Task.FromResult(new OperatorPoolReconciliation(opening,
            period.Where(row => row.PoolDelta > 0m).Sum(row => row.PoolDelta),
            -period.Where(row => row.PoolDelta < 0m).Sum(row => row.PoolDelta), closing, period.Length));
    }

    public Task<OperatorCreditReceipt?> FindOperatorCreditAsync(Guid actorId, Guid requestId)
        => Task.FromResult(_store.OperatorCredits.GetValueOrDefault((actorId, requestId)));

    public Task<bool> IsOperatorCreditReversedAsync(Guid actorId, Guid requestId)
        => Task.FromResult(_store.OperatorCredits.Values.Any(row => row.ReversesActorId == actorId && row.ReversesRequestId == requestId));

    public Task AddOperatorCreditAsync(OperatorCreditReceipt receipt)
    {
        if (!_store.OperatorCredits.TryAdd((receipt.ActorId, receipt.RequestId), receipt))
            throw new InvalidOperationException("Credit receipt already exists");
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemberProfile>> GetProfilesByAgentAsync(int agentId)
        => Task.FromResult<IReadOnlyList<MemberProfile>>(_store.MemberProfiles.Values.Where(row => row.AgentId == agentId).ToArray());

    public Task<List<Agent>> GetAgentsAsync()
    {
        return Task.FromResult(_store.Agents.Values.OrderBy(a => a.Id).ToList());
    }

    public Task<Agent?> GetAgentByIdAsync(int agentId)
    {
        _store.Agents.TryGetValue(agentId, out var agent);
        return Task.FromResult(agent);
    }

    public Task<Agent?> GetAgentByCodeAsync(string code)
    {
        var agent = _store.Agents.Values.FirstOrDefault(a =>
            a.Code.Equals(code, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult(agent);
    }

    public Task<Agent?> GetAgentByUserIdAsync(Guid userId)
    {
        var agent = _store.Agents.Values.FirstOrDefault(a => a.UserId == userId);
        return Task.FromResult(agent);
    }

    public Task CreateAgentAsync(Agent agent)
    {
        lock (_store.Agents)
        {
            if (agent.Id == 0)
                agent.Id = _store.Agents.Keys.DefaultIfEmpty().Max() + 1;
            if (!_store.Agents.TryAdd(agent.Id, agent))
                throw new InvalidOperationException("Agent already exists");
        }
        return Task.CompletedTask;
    }

    public Task UpdateAgentAsync(Agent agent)
    {
        _store.Agents[agent.Id] = agent;
        return Task.CompletedTask;
    }

    public Task<List<Machine>> GetMachinesAsync()
    {
        return Task.FromResult(_store.Machines.Values.ToList());
    }

    public Task<Machine?> GetMachineAsync(int machineId)
    {
        var machine = _store.Machines.Values.FirstOrDefault(m => m.Id == machineId);
        return Task.FromResult(machine);
    }

    public Task UpdateMachineAsync(Machine machine)
    {
        _store.Machines[machine.Id] = machine;
        _store.MachinesList = _store.Machines.Values.ToList();
        return Task.CompletedTask;
    }

    public Task<List<Offer>> GetOffersAsync()
    {
        return Task.FromResult(_store.Offers.ToList());
    }

    public Task<Offer?> GetOfferAsync(int id)
    {
        var offer = _store.Offers.FirstOrDefault(o => o.Id == id);
        return Task.FromResult<Offer?>(offer);
    }

    public Task<Offer> CreateOfferAsync(Offer offer)
    {
        return _store.CreateOfferAsync(offer);
    }

    public Task UpdateOfferAsync(Offer offer)
    {
        _store.UpdateOfferAsync(offer).GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task DeleteOfferAsync(int id)
    {
        _store.DeleteOfferAsync(id).GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task<TermsDocument?> GetTermsAsync()
    {
        return _store.GetTermsAsync();
    }

    public Task UpdateTermsAsync(TermsDocument terms)
    {
        _store.UpdateTermsAsync(terms).GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task DeleteTermsAsync()
    {
        _store.DeleteTermsAsync().GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task<Dictionary<string, string>> GetAppSettingsAsync()
    {
        return _store.GetAppSettingsAsync();
    }

    public Task UpdateAppSettingAsync(string key, string value)
    {
        _store.UpdateAppSettingAsync(key, value).GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task DeleteAppSettingAsync(string key)
    {
        _store.DeleteAppSettingAsync(key).GetAwaiter().GetResult();
        return Task.CompletedTask;
    }

    public Task<MachineSessionState?> GetMachineSessionAsync(Guid userId, int machineId)
    {
        var session = _store.MachineSessions.Values
            .FirstOrDefault(s => s.UserId == userId && s.MachineId == machineId);
        return Task.FromResult(session);
    }

    public Task<MachineSessionState?> GetMachineSessionByIdAsync(Guid sessionId)
    {
        var session = _store.MachineSessions.Values
            .FirstOrDefault(s => s.SessionId == sessionId);
        return Task.FromResult(session);
    }

    public Task<List<MachineSessionState>> GetAllMachineSessionsAsync()
    {
        return Task.FromResult(_store.MachineSessions.Values.ToList());
    }

    public Task CreateMachineSessionAsync(MachineSessionState session)
    {
        _store.MachineSessions[session.SessionId] = session;
        _store.MachineSessionStates[$"{session.UserId:N}:{session.MachineId}"] = session;
        return Task.CompletedTask;
    }

    public Task UpdateMachineSessionAsync(MachineSessionState session)
    {
        lock (_store.LedgerSync)
        {
            session.LastUpdatedUtc = DateTime.UtcNow;
            _store.MachineSessions[session.SessionId] = session;
            _store.MachineSessionStates[$"{session.UserId:N}:{session.MachineId}"] = session;
        }

        return Task.CompletedTask;
    }

    public Task DeleteMachineSessionAsync(Guid sessionId)
    {
        lock (_store.LedgerSync)
        {
            if (_store.MachineSessions.TryRemove(sessionId, out var session))
            {
                _store.MachineSessionStates.TryRemove($"{session.UserId:N}:{session.MachineId}", out _);
            }
        }

        return Task.CompletedTask;
    }

    public Task<MachineLedgerState> GetOrInitializeMachineLedgerAsync(int machineId)
    {
        if (!_store.MachineLedgers.TryGetValue(machineId, out var ledger))
        {
            _store.Machines.TryGetValue(machineId, out var machine);
            ledger = new MachineLedgerState
            {
                MachineId = machineId,
                MachineSerial = machine?.MachineSerial ?? string.Empty,
                MachineSerie = machine?.MachineSerie ?? string.Empty,
                MachineKent = machine != null && machine.VariantState.Contains("MachineKent") ? System.Text.Json.JsonDocument.Parse(machine.VariantState).RootElement.GetProperty("MachineKent").GetString() ?? string.Empty : string.Empty,
                TargetRtp = Lucky5.Domain.Game.CleanRoom.EngineConfig.Default.TargetRtp,
                LastPayoutScale = Lucky5.Domain.Game.CleanRoom.EngineConfig.Default.DefaultPayoutScale
            };
            _store.MachineLedgers[machineId] = ledger;
        }
        return Task.FromResult(ledger);
    }

    public Task UpdateMachineLedgerAsync(MachineLedgerState ledger)
    {
        lock (_store.LedgerSync)
        {
            _store.MachineLedgers[ledger.MachineId] = ledger;
        }

        return Task.CompletedTask;
    }

    public Task<GameRound?> GetLatestRoundAsync(Guid userId, int machineId)
    {
        var round = _store.ActiveRounds.Values
            .Where(r => r.UserId == userId && r.MachineId == machineId)
            .OrderByDescending(r => r.CreatedUtc)
            .FirstOrDefault();
        return Task.FromResult(round);
    }

    public Task<GameRound?> GetRoundAsync(Guid roundId)
    {
        _store.ActiveRounds.TryGetValue(roundId, out var round);
        return Task.FromResult(round);
    }

    public Task SaveRoundAsync(GameRound round)
    {
        lock (_store.LedgerSync)
        {
            _store.ActiveRounds[round.RoundId] = round;
        }

        return Task.CompletedTask;
    }

    public Task AddWalletLedgerEntryAsync(WalletLedgerEntry entry)
    {
        lock (_store.LedgerSync)
        {
            _store.Ledger.Add(entry);
            _store.WalletLedger.Add(entry);
        }

        return Task.CompletedTask;
    }

    public Task<CabinetCommandRecord?> GetCabinetCommandRecordAsync(Guid userId, Guid commandId, string idempotencyKey)
    {
        var commandKey = BuildCommandKey(userId, commandId, idempotencyKey);
        if (!_store.CabinetCommandRecords.TryGetValue(commandKey, out var record))
        {
            record = _store.CabinetCommandRecords.Values.FirstOrDefault(candidate =>
                candidate.UserId == userId
                && (candidate.CommandId == commandId || string.Equals(candidate.IdempotencyKey, idempotencyKey, StringComparison.Ordinal)));
        }

        return Task.FromResult(record);
    }

    public Task SaveCabinetCommandRecordAsync(CabinetCommandRecord record)
    {
        lock (_store.LedgerSync)
        {
            _store.CabinetCommandRecords[BuildCommandKey(record.UserId, record.CommandId, record.IdempotencyKey)] = record;
        }

        return Task.CompletedTask;
    }

    public Task<CabinetStateCursor> GetOrInitializeCabinetStateCursorAsync(Guid userId, int machineId)
    {
        var cursorKey = BuildCursorKey(userId, machineId);
        var cursor = _store.CabinetStateCursors.GetOrAdd(cursorKey, _ => new CabinetStateCursor
        {
            UserId = userId,
            MachineId = machineId
        });

        return Task.FromResult(cursor);
    }

    public Task<CabinetStateCursor> AdvanceCabinetStateCursorAsync(Guid userId, int machineId)
    {
        lock (_store.LedgerSync)
        {
            var cursorKey = BuildCursorKey(userId, machineId);
            if (!_store.CabinetStateCursors.TryGetValue(cursorKey, out var cursor))
            {
                cursor = new CabinetStateCursor
                {
                    UserId = userId,
                    MachineId = machineId
                };
                _store.CabinetStateCursors[cursorKey] = cursor;
            }

            cursor.StateVersion++;
            cursor.SequenceNumber++;
            cursor.UpdatedUtc = DateTime.UtcNow;

            return Task.FromResult(cursor);
        }
    }

    public Task SaveCabinetEventRecordAsync(CabinetEventRecord record)
    {
        lock (_store.LedgerSync)
        {
            _store.CabinetEventRecords.Enqueue(record);

            while (_store.CabinetEventRecords.Count > 512 && _store.CabinetEventRecords.TryDequeue(out _))
            {
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<CabinetEventRecord>> GetCabinetEventRecordsAfterAsync(Guid userId, int machineId, long sequenceNumber, int maxCount)
    {
        var records = _store.CabinetEventRecords
            .Where(record => record.UserId == userId
                && record.MachineId == machineId
                && record.SequenceNumber > sequenceNumber)
            .OrderBy(record => record.SequenceNumber)
            .ThenBy(record => record.CreatedUtc)
            .Take(Math.Max(0, maxCount))
            .ToArray();

        return Task.FromResult<IReadOnlyList<CabinetEventRecord>>(records);
    }

    public Task<IReadOnlyList<CabinetCommandRecord>> ListCabinetCommandRecordsAsync(int machineId, int take)
    {
        var bounded = Math.Clamp(take, 1, 1000);
        var records = _store.CabinetCommandRecords.Values
            .Where(record => record.MachineId == machineId)
            .OrderByDescending(record => record.CreatedUtc)
            .Take(bounded)
            .ToArray();
        return Task.FromResult<IReadOnlyList<CabinetCommandRecord>>(records);
    }

    public Task<IReadOnlyList<CabinetEventRecord>> ListCabinetEventRecordsAsync(int machineId, int take)
    {
        var bounded = Math.Clamp(take, 1, 1000);
        var records = _store.CabinetEventRecords
            .Where(record => record.MachineId == machineId)
            .OrderByDescending(record => record.CreatedUtc)
            .Take(bounded)
            .ToArray();
        return Task.FromResult<IReadOnlyList<CabinetEventRecord>>(records);
    }

    public Task<TokenRevocationEntry?> GetTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken)
    {
        _store.TokenRevocationEntries.TryGetValue(tokenHash, out var entry);
        return Task.FromResult(entry);
    }

    public Task SaveTokenRevocationAsync(TokenRevocationEntry entry, CancellationToken cancellationToken)
    {
        _store.TokenRevocationEntries[entry.TokenHash] = entry;
        return Task.CompletedTask;
    }

    public Task DeleteTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken)
    {
        _store.TokenRevocationEntries.TryRemove(tokenHash, out _);
        return Task.CompletedTask;
    }

    public Task RevokeAllUserTokensAsync(Guid userId, CancellationToken cancellationToken)
    {
        var keysToRemove = _store.TokenRevocationEntries
            .Where(kvp => kvp.Value.UserId == userId)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in keysToRemove)
        {
            _store.TokenRevocationEntries.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }

    public Task CleanupExpiredTokenRevocationsAsync(CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var keysToRemove = _store.TokenRevocationEntries
            .Where(kvp => kvp.Value.ExpiresUtc < now)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in keysToRemove)
        {
            _store.TokenRevocationEntries.TryRemove(key, out _);
        }

        return Task.CompletedTask;
    }

    private static string BuildCommandKey(Guid userId, Guid commandId, string idempotencyKey)
        => $"{userId:N}:{commandId:N}:{idempotencyKey}";

    private static string BuildCursorKey(Guid userId, int machineId)
        => $"{userId:N}:{machineId}";
}
