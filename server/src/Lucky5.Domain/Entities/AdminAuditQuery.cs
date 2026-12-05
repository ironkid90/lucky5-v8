namespace Lucky5.Domain.Entities;

public sealed class AdminAuditQuery
{
    public long? BeforeSequence { get; init; }
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Until { get; init; }
    public Guid? ActorId { get; init; }
    public string? Action { get; init; }
    public string? TargetType { get; init; }
    public string? TargetId { get; init; }
    public int? MachineId { get; init; }
    public string? Outcome { get; init; }

    public IQueryable<AdminAuditRecord> Apply(IQueryable<AdminAuditRecord> query)
    {
        if (BeforeSequence is long before) query = query.Where(row => row.SequenceNumber < before);
        if (From is DateTimeOffset from) query = query.Where(row => row.CreatedUtc >= from.UtcDateTime);
        if (Until is DateTimeOffset until) query = query.Where(row => row.CreatedUtc < until.UtcDateTime);
        if (ActorId is Guid actor) query = query.Where(row => row.ActorUserId == actor);
        if (Action is { Length: > 0 } action) query = query.Where(row => row.Action == action.Trim());
        if (TargetType is { Length: > 0 } target) query = query.Where(row => row.TargetType == target.Trim());
        if (TargetId is { Length: > 0 } id) query = query.Where(row => row.TargetId == id.Trim());
        if (MachineId is int machine) query = query.Where(row => row.MachineId == machine);
        if (Outcome is { Length: > 0 } outcome) query = query.Where(row => row.Outcome == outcome.Trim());
        return query.OrderByDescending(row => row.SequenceNumber);
    }
}
