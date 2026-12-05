namespace Lucky5.Domain.Entities;

public sealed class MachineSeatLease
{
    public int MachineId { get; init; }
    public Guid UserId { get; init; }
    public string ConnectionId { get; set; } = string.Empty;
    public DateTime ExpiresUtc { get; set; }
}
