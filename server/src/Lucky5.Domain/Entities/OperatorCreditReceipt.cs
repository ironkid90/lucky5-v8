namespace Lucky5.Domain.Entities;

// An immutable transfer: the wallet delta and pool delta describe the two sides.
public sealed record OperatorCreditReceipt(
    Guid ActorId, Guid RequestId, int AgentId, Guid? PlayerId, decimal PoolDelta,
    decimal WalletDelta, decimal PoolBalance, decimal? WalletBalance, string Reason,
    Guid? ReversesActorId, Guid? ReversesRequestId, DateTime CreatedUtc)
{
    public decimal OperatorFundingDelta => -(PoolDelta + WalletDelta);
}
