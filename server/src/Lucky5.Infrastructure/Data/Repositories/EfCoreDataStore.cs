using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Lucky5.Domain.Entities;
using Lucky5.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Lucky5.Infrastructure.Data.Repositories;

public class EfCoreDataStore : IDataStore
{
    private readonly Lucky5DbContext _context;
    private readonly ILogger<EfCoreDataStore> _logger;

    public EfCoreDataStore(Lucky5DbContext context, ILogger<EfCoreDataStore> logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<T> ExecuteAtomicallyAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        if (_context.Database.CurrentTransaction is { } current)
        {
            var savepoint = "lucky5_" + Guid.NewGuid().ToString("N");
            await current.CreateSavepointAsync(savepoint, cancellationToken);
            try
            {
                var result = await operation();
                await current.ReleaseSavepointAsync(savepoint, cancellationToken);
                return result;
            }
            catch
            {
                await current.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                _context.ChangeTracker.Clear();
                throw;
            }
        }

        // A serialization conflict rolls back all account and round changes, including the receipt.
        for (var attempt = 0; ; attempt++)
        {
            _context.ChangeTracker.Clear();
            await using var transaction = await _context.Database.BeginTransactionAsync(
                System.Data.IsolationLevel.Serializable, cancellationToken);
            try
            {
                var result = await operation();
                await transaction.CommitAsync(cancellationToken);
                return result;
            }
            catch (Exception error) when (attempt < 2 && IsConcurrentWrite(error))
            {
                // The next attempt reads fresh rows in a new transaction.
            }
        }
    }

    public bool IsConcurrentWrite(Exception error)
    {
        for (Exception? cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is DbUpdateConcurrencyException || cause is Npgsql.PostgresException
                { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure or Npgsql.PostgresErrorCodes.DeadlockDetected
                    or Npgsql.PostgresErrorCodes.UniqueViolation })
                return true;
        }
        return false;
    }

    public bool UsesDurableSeats => true;

    public async Task<MachineSeatLease?> GetSeatAsync(int machineId)
        => await _context.Set<MachineSeatLease>().FindAsync(machineId);

    public async Task<IReadOnlyList<MachineSeatLease>> ListExpiredSeatsAsync(DateTime now)
        => await _context.Set<MachineSeatLease>().AsNoTracking()
            .Where(seat => seat.ExpiresUtc <= now).OrderBy(seat => seat.ExpiresUtc).Take(100).ToListAsync();

    public async Task AddSeatAsync(MachineSeatLease lease)
    {
        _context.Add(lease);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateSeatAsync(MachineSeatLease lease)
    {
        _context.Update(lease);
        await _context.SaveChangesAsync();
    }

    public async Task RemoveSeatAsync(MachineSeatLease lease)
    {
        _context.Remove(lease);
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<User>> ListUsersAsync() => await _context.Users.AsNoTracking().ToListAsync();

    public async Task<IReadOnlyList<GameRound>> ListRoundsAsync(Guid? userId = null)
        => await _context.GameRounds.AsNoTracking().Where(round => !userId.HasValue || round.UserId == userId)
            .Where(round => !round.IsCompleted || (!round.IsPayoutSettled && round.WinAmount > 0))
            .ToListAsync();

    public async Task AppendAuditAsync(AdminAuditRecord record)
    {
        _context.Add(record);
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<AdminAuditRecord>> ListAuditAsync(int take, AdminAuditQuery filter)
        => await filter.Apply(_context.Set<AdminAuditRecord>().AsNoTracking()).Take(take).ToListAsync();

    public async Task<User?> GetUserByUsernameAsync(string username)
    {
        return await _context.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower());
    }

    public async Task<User?> GetUserByIdAsync(Guid userId)
    {
        return await _context.Users.FindAsync(userId);
    }

    public async Task CreateUserAsync(User user)
    {
        _context.Users.Add(user);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateUserAsync(User user)
    {
        if (_context.Entry(user).State == EntityState.Detached) _context.Users.Update(user);
        await _context.SaveChangesAsync();
    }

    public async Task<MemberProfile?> GetProfileAsync(Guid userId)
    {
        return await _context.Profiles.FindAsync(userId);
    }

    public async Task CreateProfileAsync(MemberProfile profile)
    {
        _context.Profiles.Add(profile);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateProfileAsync(MemberProfile profile)
    {
        if (_context.Entry(profile).State == EntityState.Detached) _context.Profiles.Update(profile);
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<WalletLedgerEntry>> GetWalletLedgerEntriesAsync(Guid userId)
    {
        return await _context.WalletLedgers
            .Where(x => x.UserId == userId)
            .OrderByDescending(x => x.CreatedUtc)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<OperatorCreditReceipt>> ListOperatorCreditsAsync(int agentId, int limit, OperatorCreditQuery filter)
        => await filter.Apply(_context.Set<OperatorCreditReceipt>().AsNoTracking(), agentId).Take(limit).ToListAsync();

    public async Task<OperatorPoolReconciliation> ReconcileOperatorPoolAsync(int agentId, DateTime from, DateTime until)
    {
        var receipts = _context.Set<OperatorCreditReceipt>().AsNoTracking().Where(row => row.AgentId == agentId);
        var opening = await receipts.Where(row => row.CreatedUtc < from).OrderByDescending(row => row.CreatedUtc)
            .Select(row => (decimal?)row.PoolBalance).FirstOrDefaultAsync();
        opening ??= await receipts.OrderBy(row => row.CreatedUtc)
            .Select(row => (decimal?)(row.PoolBalance - row.PoolDelta)).FirstOrDefaultAsync();
        opening ??= (await GetAgentByIdAsync(agentId))!.CreditPool;

        var closing = await receipts.Where(row => row.CreatedUtc < until).OrderByDescending(row => row.CreatedUtc)
            .Select(row => (decimal?)row.PoolBalance).FirstOrDefaultAsync() ?? opening.Value;
        var movements = await receipts.Where(row => row.CreatedUtc >= from && row.CreatedUtc < until).GroupBy(row => row.AgentId)
            .Select(group => new
            {
                Credits = group.Sum(row => row.PoolDelta > 0m ? row.PoolDelta : 0m),
                Debits = group.Sum(row => row.PoolDelta < 0m ? -row.PoolDelta : 0m),
                Count = group.Count()
            }).SingleOrDefaultAsync();
        return new OperatorPoolReconciliation(opening.Value, movements?.Credits ?? 0m, movements?.Debits ?? 0m,
            closing, movements?.Count ?? 0);
    }

    public Task<OperatorCreditReceipt?> FindOperatorCreditAsync(Guid actorId, Guid requestId)
        => _context.Set<OperatorCreditReceipt>().AsNoTracking()
            .SingleOrDefaultAsync(receipt => receipt.ActorId == actorId && receipt.RequestId == requestId);

    public Task<bool> IsOperatorCreditReversedAsync(Guid actorId, Guid requestId)
        => _context.Set<OperatorCreditReceipt>().AnyAsync(row => row.ReversesActorId == actorId && row.ReversesRequestId == requestId);

    public async Task AddOperatorCreditAsync(OperatorCreditReceipt receipt)
    {
        _context.Set<OperatorCreditReceipt>().Add(receipt);
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<MemberProfile>> GetProfilesByAgentAsync(int agentId)
        => await _context.Profiles.Where(row => row.AgentId == agentId).ToListAsync();

    public async Task<List<Agent>> GetAgentsAsync()
    {
        return await _context.Agents.ToListAsync();
    }

    public async Task<Agent?> GetAgentByIdAsync(int agentId)
    {
        return await _context.Agents.FindAsync(agentId);
    }

    public async Task<Agent?> GetAgentByCodeAsync(string code)
    {
        return await _context.Agents.FirstOrDefaultAsync(a => a.Code.ToLower() == code.ToLower());
    }

    public async Task CreateAgentAsync(Agent agent)
        {
            _context.Agents.Add(agent);
            await _context.SaveChangesAsync();
        }

        public async Task UpdateAgentAsync(Agent agent)
        {
            if (_context.Entry(agent).State == EntityState.Detached) _context.Agents.Update(agent);
            await _context.SaveChangesAsync();
        }

        public async Task<Agent?> GetAgentByUserIdAsync(Guid userId)
        {
            return await _context.Agents.FirstOrDefaultAsync(a => a.UserId == userId);
        }

    public async Task<List<Machine>> GetMachinesAsync()
    {
        return await _context.Machines.ToListAsync();
    }

    public async Task<Machine?> GetMachineAsync(int machineId)
    {
        return await _context.Machines.FindAsync(machineId);
    }

    public async Task UpdateMachineAsync(Machine machine)
    {
        _context.Machines.Update(machine);
        await _context.SaveChangesAsync();
    }

    public async Task<List<Offer>> GetOffersAsync()
    {
        return await _context.Offers.ToListAsync();
    }

    public async Task<Offer?> GetOfferAsync(int id)
    {
        return await _context.Offers.FindAsync(id);
    }

    public async Task<Offer> CreateOfferAsync(Offer offer)
    {
        if (offer.Id <= 0) _context.Offers.Add(offer);
        else _context.Offers.Update(offer);

        await _context.SaveChangesAsync();
        return offer;
    }

    public async Task UpdateOfferAsync(Offer offer)
    {
        var existing = await _context.Offers.FindAsync(offer.Id);
        if (existing != null)
        {
            existing.Title = offer.Title;
            existing.Description = offer.Description;
            existing.BonusAmount = offer.BonusAmount;
            await _context.SaveChangesAsync();
        }
    }

    public async Task DeleteOfferAsync(int id)
    {
        var existing = await _context.Offers.FindAsync(id);
        if (existing != null)
        {
            _context.Offers.Remove(existing);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<TermsDocument?> GetTermsAsync()
    {
        return await _context.TermsDocuments.FirstOrDefaultAsync();
    }

    public async Task UpdateTermsAsync(TermsDocument terms)
    {
        var existing = await _context.TermsDocuments.FirstOrDefaultAsync();
        if (existing != null)
        {
            existing.Version = terms.Version;
            existing.BodyMarkdown = terms.BodyMarkdown;
            existing.UpdatedUtc = DateTime.UtcNow;
        }
        else
        {
            _context.TermsDocuments.Add(terms);
        }
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<CabinetCommandRecord>> ListCabinetCommandRecordsAsync(int machineId, int take)
    {
        var bounded = Math.Clamp(take, 1, 1000);
        return await _context.CabinetCommandRecords
            .Where(record => record.MachineId == machineId)
            .OrderByDescending(record => record.CreatedUtc)
            .Take(bounded)
            .ToListAsync();
    }

    public async Task<IReadOnlyList<CabinetEventRecord>> ListCabinetEventRecordsAsync(int machineId, int take)
    {
        var bounded = Math.Clamp(take, 1, 1000);
        return await _context.CabinetEventRecords
            .Where(record => record.MachineId == machineId)
            .OrderByDescending(record => record.CreatedUtc)
            .Take(bounded)
            .ToListAsync();
    }

    public async Task DeleteTermsAsync()
    {
        var existing = await _context.TermsDocuments.FirstOrDefaultAsync();
        if (existing != null)
        {
            _context.TermsDocuments.Remove(existing);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<Dictionary<string, string>> GetAppSettingsAsync()
    {
        return await _context.AppSettings.ToDictionaryAsync(s => s.Key, s => s.Value);
    }

    public async Task UpdateAppSettingAsync(string key, string value)
    {
        _context.AppSettings.Update(new AppSetting { Key = key, Value = value });
        await _context.SaveChangesAsync();
    }

    public async Task DeleteAppSettingAsync(string key)
    {
        var existing = await _context.AppSettings.FindAsync(key);
        if (existing != null)
        {
            _context.AppSettings.Remove(existing);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<MachineSessionState?> GetMachineSessionAsync(Guid userId, int machineId)
    {
        return await _context.MachineSessions
            .FirstOrDefaultAsync(s => s.UserId == userId && s.MachineId == machineId);
    }

    public async Task<MachineSessionState?> GetMachineSessionByIdAsync(Guid sessionId)
    {
        return await _context.MachineSessions.FindAsync(sessionId);
    }

    public async Task<List<MachineSessionState>> GetAllMachineSessionsAsync()
    {
        return await _context.MachineSessions.ToListAsync();
    }

    public async Task CreateMachineSessionAsync(MachineSessionState session)
    {
        _context.MachineSessions.Add(session);
        await _context.SaveChangesAsync();
    }

    public async Task UpdateMachineSessionAsync(MachineSessionState session)
    {
        // Optimistic concurrency is handled by LastUpdatedUtc token
        session.LastUpdatedUtc = DateTime.UtcNow;
        _context.MachineSessions.Update(session);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException ex) when (_context.Database.CurrentTransaction is null)
        {
            _logger.LogError(ex, "Concurrency conflict updating MachineSession {SessionId}", session.SessionId);
            throw new InvalidOperationException("The session was updated by another process. Please try again.", ex);
        }
    }

    public async Task DeleteMachineSessionAsync(Guid sessionId)
    {
        var session = await _context.MachineSessions.FindAsync(sessionId);
        if (session != null)
        {
            _context.MachineSessions.Remove(session);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<MachineLedgerState> GetOrInitializeMachineLedgerAsync(int machineId)
    {
        var ledger = await _context.MachineLedgers.FindAsync(machineId);
        if (ledger == null)
        {
            var machine = await _context.Machines.FindAsync(machineId);
            ledger = new MachineLedgerState
            {
                MachineId = machineId,
                MachineSerial = machine?.MachineSerial ?? string.Empty,
                MachineSerie = machine?.MachineSerie ?? string.Empty,
                MachineKent = machine != null && machine.VariantState.Contains("MachineKent") ? System.Text.Json.JsonDocument.Parse(machine.VariantState).RootElement.GetProperty("MachineKent").GetString() ?? string.Empty : string.Empty
            };
            _context.MachineLedgers.Add(ledger);
            await _context.SaveChangesAsync();
        }
        return ledger;
    }

    public async Task UpdateMachineLedgerAsync(MachineLedgerState ledger)
    {
        _context.MachineLedgers.Update(ledger);
        await _context.SaveChangesAsync();
    }

    public async Task<GameRound?> GetLatestRoundAsync(Guid userId, int machineId)
    {
        return await _context.GameRounds
            .Where(r => r.UserId == userId && r.MachineId == machineId)
            .OrderByDescending(r => r.CreatedUtc)
            .FirstOrDefaultAsync();
    }

    public async Task<GameRound?> GetRoundAsync(Guid roundId)
    {
        return await _context.GameRounds.FindAsync(roundId);
    }

    public async Task SaveRoundAsync(GameRound round)
    {
        var existing = await _context.GameRounds.FindAsync(round.RoundId);
        if (existing == null)
        {
            _context.GameRounds.Add(round);
        }
        else
        {
            _context.Entry(existing).CurrentValues.SetValues(round);
            
            // EF Core Change tracking might not pick up deeply nested JSON property changes 
            // if the object reference itself didn't change, but we use value converters which 
            // serialize the entire object. We mark them modified to be safe.
            _context.Entry(existing).Property(x => x.InitialCards).IsModified = true;
            _context.Entry(existing).Property(x => x.FinalCards).IsModified = true;
            _context.Entry(existing).Property(x => x.CleanRoomState).IsModified = true;
            _context.Entry(existing).Property(x => x.DoubleUpSession).IsModified = true;
        }

        await _context.SaveChangesAsync();
    }

    public async Task AddWalletLedgerEntryAsync(WalletLedgerEntry entry)
    {
        _context.WalletLedgers.Add(entry);
        await _context.SaveChangesAsync();
    }

    public async Task<CabinetCommandRecord?> GetCabinetCommandRecordAsync(Guid userId, Guid commandId, string idempotencyKey)
    {
        return await _context.CabinetCommandRecords
            .FirstOrDefaultAsync(record => record.UserId == userId
                && (record.CommandId == commandId || record.IdempotencyKey == idempotencyKey));
    }

    public async Task SaveCabinetCommandRecordAsync(CabinetCommandRecord record)
    {
        var existing = await GetCabinetCommandRecordAsync(record.UserId, record.CommandId, record.IdempotencyKey);
        if (existing is null)
        {
            _context.CabinetCommandRecords.Add(record);
        }
        else
        {
            _context.Entry(existing).CurrentValues.SetValues(record);
        }

        await _context.SaveChangesAsync();
    }

    public async Task<CabinetStateCursor> GetOrInitializeCabinetStateCursorAsync(Guid userId, int machineId)
    {
        var cursor = await _context.CabinetStateCursors.FindAsync(userId, machineId);
        if (cursor is not null)
        {
            return cursor;
        }

        cursor = new CabinetStateCursor
        {
            UserId = userId,
            MachineId = machineId
        };
        _context.CabinetStateCursors.Add(cursor);
        await _context.SaveChangesAsync();
        return cursor;
    }

    public async Task<CabinetStateCursor> AdvanceCabinetStateCursorAsync(Guid userId, int machineId)
    {
        var cursor = await GetOrInitializeCabinetStateCursorAsync(userId, machineId);
        cursor.StateVersion++;
        cursor.SequenceNumber++;
        cursor.UpdatedUtc = DateTime.UtcNow;
        _context.CabinetStateCursors.Update(cursor);
        await _context.SaveChangesAsync();
        return cursor;
    }

    public async Task SaveCabinetEventRecordAsync(CabinetEventRecord record)
    {
        _context.CabinetEventRecords.Add(record);
        await _context.SaveChangesAsync();
    }

    public async Task<IReadOnlyList<CabinetEventRecord>> GetPendingCabinetEventsAsync(int limit)
        => await _context.CabinetEventRecords.AsNoTracking().Where(record => record.PublishedUtc == null)
            .OrderBy(record => record.CreatedUtc).ThenBy(record => record.SequenceNumber).Take(limit).ToListAsync();

    public Task MarkCabinetEventPublishedAsync(Guid eventId, DateTime publishedUtc)
        => _context.CabinetEventRecords.Where(record => record.EventId == eventId && record.PublishedUtc == null)
            .ExecuteUpdateAsync(update => update.SetProperty(record => record.PublishedUtc, publishedUtc));

    public async Task<IReadOnlyList<CabinetEventRecord>> GetCabinetEventRecordsAfterAsync(Guid userId, int machineId, long sequenceNumber, int maxCount)
    {
        return await _context.CabinetEventRecords
            .Where(record => record.UserId == userId
                && record.MachineId == machineId
                && record.SequenceNumber > sequenceNumber)
            .OrderBy(record => record.SequenceNumber)
            .ThenBy(record => record.CreatedUtc)
            .Take(Math.Max(0, maxCount))
            .ToListAsync();
    }

    public Task<TokenRevocationEntry?> GetTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken)
        => _context.Set<TokenRevocationEntry>().AsNoTracking()
            .SingleOrDefaultAsync(entry => entry.TokenHash == tokenHash, cancellationToken);

    public async Task SaveTokenRevocationAsync(TokenRevocationEntry entry, CancellationToken cancellationToken)
    {
        var rows = _context.Set<TokenRevocationEntry>();
        if (await rows.AnyAsync(row => row.TokenHash == entry.TokenHash, cancellationToken)) return;
        rows.Add(entry);
        await _context.SaveChangesAsync(cancellationToken);
    }

    public Task DeleteTokenRevocationAsync(string tokenHash, CancellationToken cancellationToken)
        => _context.Set<TokenRevocationEntry>().Where(row => row.TokenHash == tokenHash).ExecuteDeleteAsync(cancellationToken);

    public Task RevokeAllUserTokensAsync(Guid userId, CancellationToken cancellationToken)
        => Task.CompletedTask;

    public Task CleanupExpiredTokenRevocationsAsync(CancellationToken cancellationToken)
        => _context.Set<TokenRevocationEntry>().Where(row => row.ExpiresUtc <= DateTime.UtcNow).ExecuteDeleteAsync(cancellationToken);
}
