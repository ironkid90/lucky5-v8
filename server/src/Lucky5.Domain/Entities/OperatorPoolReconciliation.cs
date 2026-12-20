namespace Lucky5.Domain.Entities;

public sealed record OperatorPoolReconciliation(decimal OpeningBalance, decimal PoolCredits, decimal PoolDebits,
    decimal ClosingBalance, int ReceiptCount)
{
    public decimal Discrepancy => OpeningBalance + PoolCredits - PoolDebits - ClosingBalance;
}
