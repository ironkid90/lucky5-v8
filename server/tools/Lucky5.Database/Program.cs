using System.Text.Json;
using Lucky5.Domain.Entities;
using Lucky5.Infrastructure.Data;
using Lucky5.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

if (args is not ["migrate"] and not ["create-admin", _] and not ["import-snapshot", _])
{
    Console.Error.WriteLine("Use migrate, create-admin USERNAME, or import-snapshot PATH.");
    return 1;
}
var connection = Environment.GetEnvironmentVariable("LUCKY5_DATABASE_CONNECTION")
    ?? throw new InvalidOperationException("Set LUCKY5_DATABASE_CONNECTION for the target database.");
await using var db = new Lucky5DbContext(new DbContextOptionsBuilder<Lucky5DbContext>().UseNpgsql(connection).Options);
await db.Database.MigrateAsync();

if (args is ["create-admin", var username])
{
    var password = Environment.GetEnvironmentVariable("LUCKY5_BOOTSTRAP_ADMIN_PASSWORD");
    if (string.IsNullOrWhiteSpace(password) || password.Length < 12)
        throw new InvalidOperationException("Supply LUCKY5_BOOTSTRAP_ADMIN_PASSWORD with at least 12 characters.");
    await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
    if (await db.Users.AnyAsync())
        throw new InvalidOperationException("Bootstrap requires an empty users table. Use the operator tools for additional accounts.");
    var admin = new User { Username = username, FullName = username, Role = "admin", IsOtpVerified = true,
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(password) };
    db.AddRange(admin, new MemberProfile { UserId = admin.Id, Username = username, DisplayName = username,
        FullName = username, GeneratedID = admin.GeneratedID });
    await db.SaveChangesAsync();
    await transaction.CommitAsync();
    Console.WriteLine("Created the first administrator.");
}
else if (args is ["import-snapshot", var path])
{
    await using var file = File.OpenRead(path);
    var source = await JsonSerializer.DeserializeAsync<PersistentStateSnapshot>(file, new JsonSerializerOptions(JsonSerializerDefaults.Web))
        ?? throw new InvalidOperationException("Snapshot is empty.");
    if (source.SchemaVersion != PersistentStateSnapshot.CurrentSchemaVersion)
        throw new InvalidOperationException("Unsupported snapshot schema version.");
    var activeSessions = source.MachineSessions.Where(session => session.MachineCredits > 0 || session.ReservedStake > 0
        || source.ActiveRounds.Any(round => round.MachineId == session.MachineId && round.UserId == session.UserId
            && (!round.IsCompleted || round.OutstandingAward > 0))).ToArray();
    if (activeSessions.GroupBy(session => session.MachineId).Any(group => group.Count() != 1)
        || source.MachineSessions.GroupBy(session => (session.UserId, session.MachineId)).Any(group => group.Count() != 1))
        throw new InvalidOperationException("The snapshot has conflicting sessions. Resolve their owners and balances before import.");

    await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
    if (await db.Users.AnyAsync() || await db.GameRounds.AnyAsync() || await db.WalletLedgers.AnyAsync()
        || await db.Set<AdminAuditRecord>().AnyAsync())
        throw new InvalidOperationException("Snapshot import requires an empty transactional store.");
    foreach (var machine in source.Machines)
    {
        var seeded = await db.Machines.FindAsync(machine.Id);
        if (seeded is null) db.Add(machine);
        else db.Entry(seeded).CurrentValues.SetValues(machine);
    }
    db.AddRange(source.Users);
    db.AddRange(source.Profiles);
    db.AddRange(source.Agents);
    db.AddRange(source.MachineSessions);
    db.AddRange(source.MachineLedgers);
    db.AddRange(source.ActiveRounds);
    db.AddRange(source.WalletLedgerEntries);
    db.AddRange(source.OperatorCredits);
    foreach (var audit in source.Audit.OrderBy(row => row.SequenceNumber))
    {
        var metadata = JsonSerializer.Serialize(audit.Metadata);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "AdminAuditRecord"
                ("Id", "SequenceNumber", "CreatedUtc", "ActorUserId", "ActorRole", "Action", "TargetType",
                 "TargetId", "MachineId", "CabinetDeviceId", "Outcome", "Reason", "Metadata")
            OVERRIDING SYSTEM VALUE
            VALUES ({audit.Id}, {audit.SequenceNumber}, {audit.CreatedUtc}, {audit.ActorUserId},
                    {audit.ActorRole}, {audit.Action}, {audit.TargetType}, {audit.TargetId}, {audit.MachineId},
                    {audit.CabinetDeviceId}, {audit.Outcome}, {audit.Reason}, CAST({metadata} AS jsonb))
            """);
    }
    var now = DateTime.UtcNow;
    db.AddRange(activeSessions.Select(session => new MachineSeatLease
    {
        MachineId = session.MachineId, UserId = session.UserId, ConnectionId = "snapshot-import",
        ExpiresUtc = now.AddMinutes(5)
    }));
    await db.SaveChangesAsync();
    await db.Database.ExecuteSqlRawAsync("SELECT setval(pg_get_serial_sequence('\"Agents\"', 'Id'), GREATEST(COALESCE((SELECT MAX(\"Id\") FROM \"Agents\"), 0), 1))");
    await db.Database.ExecuteSqlRawAsync("""
        SELECT setval(pg_get_serial_sequence('"AdminAuditRecord"', 'SequenceNumber'),
            GREATEST(COALESCE(MAX("SequenceNumber"), 0), 1), COUNT(*) > 0) FROM "AdminAuditRecord"
        """);
    var profiles = await db.Profiles.AsNoTracking().ToDictionaryAsync(row => row.UserId);
    var agents = await db.Agents.AsNoTracking().ToDictionaryAsync(row => row.Id);
    var sessions = await db.MachineSessions.AsNoTracking().ToDictionaryAsync(row => row.SessionId);
    var rounds = await db.GameRounds.AsNoTracking().ToDictionaryAsync(row => row.RoundId);
    if (source.Profiles.Any(row => profiles[row.UserId].WalletBalance != row.WalletBalance || profiles[row.UserId].Credit != row.Credit)
        || source.Agents.Any(row => agents[row.Id].CreditPool != row.CreditPool)
        || source.MachineSessions.Any(row => sessions[row.SessionId].MachineCredits != row.MachineCredits
            || sessions[row.SessionId].ReservedStake != row.ReservedStake)
        || source.ActiveRounds.Any(row => rounds[row.RoundId].OutstandingAward != row.OutstandingAward
            || rounds[row.RoundId].SettledAmount != row.SettledAmount))
        throw new InvalidOperationException("Restored account balances or round obligations differ from the snapshot.");
    await transaction.CommitAsync();
    Console.WriteLine($"Imported {source.Users.Count} users, {source.MachineSessions.Count} sessions and {source.WalletLedgerEntries.Count} entries.");
}
else
{
    Console.WriteLine("PostgreSQL migrations applied.");
}
return 0;
