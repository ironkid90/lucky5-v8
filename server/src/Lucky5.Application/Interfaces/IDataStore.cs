using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Lucky5.Domain.Entities;

namespace Lucky5.Application.Interfaces;

public interface IDataStore
{
    Task<T> ExecuteAtomicallyAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
        => operation();

    bool IsConcurrentWrite(Exception error) => false;

    bool UsesDurableSeats => false;
    Task<MachineSeatLease?> GetSeatAsync(int machineId) => Task.FromResult<MachineSeatLease?>(null);
    Task<IReadOnlyList<MachineSeatLease>> ListExpiredSeatsAsync(DateTime now)
        => Task.FromResult<IReadOnlyList<MachineSeatLease>>([]);
    Task AddSeatAsync(MachineSeatLease lease) => throw new NotSupportedException();
    Task UpdateSeatAsync(MachineSeatLease lease) => throw new NotSupportedException();
    Task RemoveSeatAsync(MachineSeatLease lease) => throw new NotSupportedException();

    Task<IReadOnlyList<User>> ListUsersAsync() => throw new NotSupportedException();
    Task<IReadOnlyList<GameRound>> ListRoundsAsync(Guid? userId = null)
        => throw new NotSupportedException();
    Task AppendAuditAsync(AdminAuditRecord record) => throw new NotSupportedException();
    Task<IReadOnlyList<AdminAuditRecord>> ListAuditAsync(int take, AdminAuditQuery filter)
        => throw new NotSupportedException();

    Task<User?> GetUserByUsernameAsync(string username);
    Task<User?> GetUserByIdAsync(Guid userId);
    Task UpdateUserAsync(User user);
    Task CreateUserAsync(User user);
    Task<MemberProfile?> GetProfileAsync(Guid userId);
    Task UpdateProfileAsync(MemberProfile profile);
    Task CreateProfileAsync(MemberProfile profile);
    Task<IReadOnlyList<WalletLedgerEntry>> GetWalletLedgerEntriesAsync(Guid userId);

    Task<IReadOnlyList<OperatorCreditReceipt>> ListOperatorCreditsAsync(int agentId, int limit, OperatorCreditQuery filter)
        => throw new NotSupportedException();
    Task<OperatorPoolReconciliation> ReconcileOperatorPoolAsync(int agentId, DateTime from, DateTime until)
        => throw new NotSupportedException();
    Task<OperatorCreditReceipt?> FindOperatorCreditAsync(Guid actorId, Guid requestId)
        => throw new NotSupportedException();
    Task<bool> IsOperatorCreditReversedAsync(Guid actorId, Guid requestId)
        => throw new NotSupportedException();
    Task AddOperatorCreditAsync(OperatorCreditReceipt receipt)
        => throw new NotSupportedException();

    Task<IReadOnlyList<MemberProfile>> GetProfilesByAgentAsync(int agentId)
        => throw new NotSupportedException();
    Task<List<Agent>> GetAgentsAsync();
    Task<Agent?> GetAgentByIdAsync(int agentId);
        Task<Agent?> GetAgentByCodeAsync(string code);
        Task<Agent?> GetAgentByUserIdAsync(Guid userId);
        Task CreateAgentAsync(Agent agent);
        Task UpdateAgentAsync(Agent agent);

    Task<List<Machine>> GetMachinesAsync();
    Task<Machine?> GetMachineAsync(int machineId);
    Task UpdateMachineAsync(Machine machine) => throw new NotSupportedException();
    Task<List<Offer>> GetOffersAsync();
    Task<Offer?> GetOfferAsync(int id);
    Task<Offer> CreateOfferAsync(Offer offer);
    Task UpdateOfferAsync(Offer offer);
    Task DeleteOfferAsync(int id);

    Task<TermsDocument?> GetTermsAsync();
    Task UpdateTermsAsync(TermsDocument terms);
    Task DeleteTermsAsync();

    Task<Dictionary<string, string>> GetAppSettingsAsync();
    Task UpdateAppSettingAsync(string key, string value);
    Task DeleteAppSettingAsync(string key);

    Task<MachineSessionState?> GetMachineSessionAsync(Guid userId, int machineId);
    Task<MachineSessionState?> GetMachineSessionByIdAsync(Guid sessionId);
    Task<List<MachineSessionState>> GetAllMachineSessionsAsync();
    Task CreateMachineSessionAsync(MachineSessionState session);
    Task UpdateMachineSessionAsync(MachineSessionState session);
    Task DeleteMachineSessionAsync(Guid sessionId);

    Task<MachineLedgerState> GetOrInitializeMachineLedgerAsync(int machineId);
    Task UpdateMachineLedgerAsync(MachineLedgerState ledger);

    Task<GameRound?> GetLatestRoundAsync(Guid userId, int machineId);
    Task<GameRound?> GetRoundAsync(Guid roundId);
    Task SaveRoundAsync(GameRound round);

    Task AddWalletLedgerEntryAsync(WalletLedgerEntry entry);

    Task<CabinetCommandRecord?> GetCabinetCommandRecordAsync(Guid userId, Guid commandId, string idempotencyKey);
    Task SaveCabinetCommandRecordAsync(CabinetCommandRecord record);
    Task<CabinetStateCursor> GetOrInitializeCabinetStateCursorAsync(Guid userId, int machineId);
    Task<CabinetStateCursor> AdvanceCabinetStateCursorAsync(Guid userId, int machineId);
    Task SaveCabinetEventRecordAsync(CabinetEventRecord record);
    Task<IReadOnlyList<CabinetEventRecord>> GetPendingCabinetEventsAsync(int limit)
        => Task.FromResult<IReadOnlyList<CabinetEventRecord>>([]);
    Task MarkCabinetEventPublishedAsync(Guid eventId, DateTime publishedUtc) => Task.CompletedTask;
    Task<IReadOnlyList<CabinetEventRecord>> GetCabinetEventRecordsAfterAsync(Guid userId, int machineId, long sequenceNumber, int maxCount);
    Task<IReadOnlyList<CabinetCommandRecord>> ListCabinetCommandRecordsAsync(int machineId, int take)
        => Task.FromResult<IReadOnlyList<CabinetCommandRecord>>([]);
    Task<IReadOnlyList<CabinetEventRecord>> ListCabinetEventRecordsAsync(int machineId, int take)
        => Task.FromResult<IReadOnlyList<CabinetEventRecord>>([]);

    // Token revocation
    Task<TokenRevocationEntry?> GetTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken);
    Task SaveTokenRevocationAsync(TokenRevocationEntry entry, CancellationToken cancellationToken);
    Task DeleteTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken);
    Task RevokeAllUserTokensAsync(Guid userId, CancellationToken cancellationToken);
    Task CleanupExpiredTokenRevocationsAsync(CancellationToken cancellationToken);
}
