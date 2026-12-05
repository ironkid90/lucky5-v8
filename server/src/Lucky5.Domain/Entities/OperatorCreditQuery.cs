namespace Lucky5.Domain.Entities;

public sealed class OperatorCreditQuery
{
    public DateTimeOffset? From { get; init; }
    public DateTimeOffset? Until { get; init; }
    public Guid? ActorId { get; init; }
    public Guid? PlayerId { get; init; }
    public Guid? RequestId { get; init; }

    public IOrderedQueryable<OperatorCreditReceipt> Apply(IQueryable<OperatorCreditReceipt> query, int agentId)
    {
        query = query.Where(row => row.AgentId == agentId);
        if (From is DateTimeOffset from) query = query.Where(row => row.CreatedUtc >= from.UtcDateTime);
        if (Until is DateTimeOffset until) query = query.Where(row => row.CreatedUtc < until.UtcDateTime);
        if (ActorId is Guid actor) query = query.Where(row => row.ActorId == actor);
        if (PlayerId is Guid player) query = query.Where(row => row.PlayerId == player);
        if (RequestId is Guid request) query = query.Where(row => row.RequestId == request);
        return query.OrderByDescending(row => row.CreatedUtc).ThenByDescending(row => row.RequestId).ThenByDescending(row => row.ActorId);
    }
}
