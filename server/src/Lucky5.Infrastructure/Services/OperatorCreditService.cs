namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Interfaces;
using Lucky5.Domain.Entities;

public sealed class OperatorCreditService(IDataStore store, Lucky5.Application.Contracts.IAdminAuditService? audit = null)
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public Task<OperatorCreditReceipt> FundPoolAsync(Guid actorId, int agentId, Guid requestId,
        decimal amount, string reason, CancellationToken ct)
    {
        if (amount <= 0) throw new ArgumentException("Funding must be positive");
        return PostAsync(actorId, agentId, null, requestId, amount, 0m, reason, null, null, ct);
    }

    public Task<OperatorCreditReceipt> TransferAsync(Guid actorId, int agentId, Guid playerId,
        Guid requestId, decimal playerDelta, string reason, CancellationToken ct)
        => PostAsync(actorId, agentId, playerId, requestId, -playerDelta, playerDelta, reason, null, null, ct);

    public Task<OperatorCreditReceipt> AdjustWalletAsync(Guid actorId, Guid playerId, Guid requestId,
        decimal amount, string reason, CancellationToken ct)
        => PostAsync(actorId, 0, playerId, requestId, 0m, amount, reason, null, null, ct);

    public Task<OperatorCreditReceipt> RechargeAsync(Guid actorId, Guid playerId, Guid requestId,
        decimal amount, string reason, CancellationToken ct)
    {
        if (amount <= 0m || amount != decimal.Round(amount, 2) || string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A valid recharge amount and reason are required");
        var bonusRate = amount switch
        {
            >= 10_000_000m => 0.20m,
            >= 5_000_000m => 0.15m,
            >= 1_000_000m => 0.10m,
            >= 500_000m => 0.05m,
            _ => 0m
        };
        var bonus = decimal.Round(amount * bonusRate, 2, MidpointRounding.ToEven);
        return PostAsync(actorId, 0, playerId, requestId, 0m, amount + bonus,
            FormattableString.Invariant($"Recharge {amount:F2} and bonus {bonus:F2}. {reason.Trim()}"),
            null, null, ct, recharge: true);
    }

    public async Task<OperatorCreditReceipt> ReverseAsync(Guid actorId, int agentId, Guid originalActorId,
        Guid originalRequestId, Guid requestId, string reason, CancellationToken ct)
    {
        await RequireAdminAsync(actorId);
        var original = await store.FindOperatorCreditAsync(originalActorId, originalRequestId);
        if (original is null || original.AgentId != agentId || original.ReversesRequestId.HasValue)
            throw new KeyNotFoundException("Original credit receipt not found");
        return await PostAsync(actorId, agentId, original.PlayerId, requestId, -original.PoolDelta,
            -original.WalletDelta, reason, originalActorId, originalRequestId, ct);
    }

    public async Task<IReadOnlyList<OperatorCreditReceipt>> ListAsync(Guid actorId, int agentId, int limit, OperatorCreditQuery? filter = null)
    {
        await RequireOperatorAsync(actorId, agentId, adminOnly: false);
        return await store.ListOperatorCreditsAsync(agentId, Math.Clamp(limit, 1, 200), filter ?? new OperatorCreditQuery());
    }

    public Task<OperatorPoolReconciliation> ReconcileAsync(Guid actorId, int agentId, DateTimeOffset from,
        DateTimeOffset until, CancellationToken ct)
    {
        if (from >= until) throw new ArgumentException("Select a valid reconciliation period");
        return store.ExecuteAtomicallyAsync(async () =>
        {
            await RequireOperatorAsync(actorId, agentId, adminOnly: false);
            var agent = await store.GetAgentByIdAsync(agentId) ?? throw new KeyNotFoundException("Agent not found");
            var now = DateTimeOffset.UtcNow;
            var report = await store.ReconcileOperatorPoolAsync(agentId, from.UtcDateTime, until.UtcDateTime);
            return until >= now ? report with { ClosingBalance = agent.CreditPool } : report;
        }, ct);
    }

    private async Task<OperatorCreditReceipt> PostAsync(Guid actorId, int agentId, Guid? playerId,
        Guid requestId, decimal poolDelta, decimal walletDelta, string reason,
        Guid? reversedActorId, Guid? reversedRequestId, CancellationToken ct, bool recharge = false)
    {
        reason = reason?.Trim() ?? string.Empty;
        if (requestId == Guid.Empty || reason.Length is < 3 or > 160)
            throw new ArgumentException("A request ID and a reason of 3–160 characters are required");
        var amount = Math.Abs(poolDelta == 0m ? walletDelta : poolDelta);
        var limit = recharge || reversedRequestId.HasValue ? 120_000_000m : 10_000_000m;
        if (amount == 0 || amount > limit || amount != decimal.Round(amount, 2))
            throw new ArgumentException("Enter a valid credit amount with at most two decimal places");

        await Gate.WaitAsync(ct);
        try
        {
            return await store.ExecuteAtomicallyAsync(async () =>
            {
                await RequireOperatorAsync(actorId, agentId, adminOnly: agentId == 0 || playerId is null || reversedRequestId.HasValue);
                var existing = await store.FindOperatorCreditAsync(actorId, requestId);
                if (existing is not null)
                {
                    if (existing.AgentId != agentId || existing.PlayerId != playerId || existing.PoolDelta != poolDelta
                        || existing.WalletDelta != walletDelta || existing.Reason != reason
                        || existing.ReversesActorId != reversedActorId || existing.ReversesRequestId != reversedRequestId)
                        throw new InvalidOperationException("Request ID belongs to a different credit operation");
                    return existing;
                }

                var agent = agentId == 0 ? null : await store.GetAgentByIdAsync(agentId)
                    ?? throw new KeyNotFoundException("Agent not found");
                MemberProfile? wallet = null;
                if (playerId is Guid target)
                {
                    var player = await store.GetUserByIdAsync(target) ?? throw new KeyNotFoundException("Player not found");
                    wallet = await store.GetProfileAsync(target) ?? throw new KeyNotFoundException("Player wallet not found");
                    if (!player.Role.Equals("player", StringComparison.OrdinalIgnoreCase)
                        || (agentId != 0 && wallet.AgentId != agentId && !reversedRequestId.HasValue))
                        throw new UnauthorizedAccessException("Player is outside this agent's scope");
                }

                if (reversedActorId is Guid origin && reversedRequestId is Guid original
                    && await store.IsOperatorCreditReversedAsync(origin, original))
                    throw new InvalidOperationException("Receipt was already reversed");

                if (agent is { IsActive: false } && !reversedRequestId.HasValue)
                    throw new InvalidOperationException("Agent is inactive");
                if (agent?.CreditPool + poolDelta < 0 || wallet?.WalletBalance + walletDelta < 0)
                    throw new InvalidOperationException("Insufficient available credits");

                if (agent is not null)
                {
                    agent.CreditPool += poolDelta;
                    await store.UpdateAgentAsync(agent);
                }
                if (wallet is not null)
                {
                    wallet.WalletBalance += walletDelta;
                    if (recharge)
                    {
                        wallet.BonusRechargeCount++;
                        wallet.BonusDate = DateTime.UtcNow;
                    }
                    await store.UpdateProfileAsync(wallet);
                    await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
                    {
                        UserId = wallet.UserId, Amount = walletDelta, BalanceAfter = wallet.WalletBalance,
                        Type = recharge ? "OperatorRecharge" : "OperatorTransfer", Reference = $"{actorId:N}:{requestId:N}"
                    });
                }

                var now = DateTime.UtcNow;
                var created = new DateTime(now.Ticks - now.Ticks % 10, DateTimeKind.Utc);
                var entry = new OperatorCreditReceipt(actorId, requestId, agentId, playerId, poolDelta, walletDelta,
                    agent?.CreditPool ?? 0m, wallet?.WalletBalance, reason, reversedActorId, reversedRequestId, created);
                await store.AddOperatorCreditAsync(entry);
                if (audit is not null)
                {
                    var operatorUser = await store.GetUserByIdAsync(actorId);
                    await audit.AppendAsync(new Lucky5.Application.Contracts.AdminAuditWriteDto(actorId,
                        operatorUser!.Role, reversedRequestId.HasValue ? "credit.reverse" : recharge ? "credit.recharge" : playerId.HasValue ? "credit.transfer" : "credit.fund",
                        "operator_credit_receipt", requestId.ToString("D"),
                        Reason: reason, Metadata: new Dictionary<string, string>
                        {
                            ["agentId"] = agentId.ToString(),
                            ["playerId"] = playerId?.ToString("D") ?? ""
                        }), ct);
                }
                return entry;
            }, ct);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async Task RequireOperatorAsync(Guid actorId, int agentId, bool adminOnly)
    {
        var user = await store.GetUserByIdAsync(actorId);
        if (user is { IsActive: true } && user.Role.Equals("admin", StringComparison.OrdinalIgnoreCase)) return;
        if (!adminOnly && user is { IsActive: true } && user.Role.Equals("agent", StringComparison.OrdinalIgnoreCase)
            && await store.GetAgentByUserIdAsync(actorId) is { IsActive: true } owned && owned.Id == agentId)
            return;
        throw new UnauthorizedAccessException("Operator scope required");
    }

    private Task RequireAdminAsync(Guid actorId) => RequireOperatorAsync(actorId, 0, adminOnly: true);
}
