namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using Lucky5.Application.Requests;

public sealed partial class GameService
{
    public Task<bool> ReleaseStakeAsync(Guid userId, int machineId, Guid? reservationId, bool expiredOnly, CancellationToken cancellationToken)
        => WithSessionGateAsync(userId, machineId, cancellationToken, async () =>
        {
            var session = await store.GetMachineSessionAsync(userId, machineId);
            if (session is null || session.ReservedStake <= 0m) return false;
            if (reservationId.HasValue && reservationId != session.ReservationId)
                throw new InvalidOperationException("Reservation does not belong to this machine session");
            if (expiredOnly && session.ReservationExpiresUtc > DateTime.UtcNow) return false;
            await ReleaseStakeCoreAsync(session, expiredOnly ? "expired" : "cancelled");
            return true;
        }, enforceSeat: !expiredOnly);

    private async Task ReleaseStakeCoreAsync(MachineSessionState session, string status)
    {
        if (session.ReservedStake <= 0m) return;
        session.MachineCredits += session.ReservedStake;
        session.ReservedStake = 0m;
        session.ReservationId = null;
        session.ReservationExpiresUtc = null;
        session.ReservationStatus = status;
        session.LastUpdatedUtc = DateTime.UtcNow;
        await store.UpdateMachineSessionAsync(session);
        await store.AdvanceCabinetStateCursorAsync(session.UserId, session.MachineId);
        InvalidateCaches(session.UserId, session.MachineId);
    }

    private Task<bool> ReserveStakeAsync(Guid userId, int machineId, decimal amount, Guid reservationId, CancellationToken cancellationToken)
        => WithSessionGateAsync(userId, machineId, cancellationToken, async () =>
        {
            await RequireProfileAsync(userId);
            var machine = await RequireMachineAsync(machineId);
            var session = await RequireMachineSessionAsync(userId, machineId, false);
            if (session.ReservationRequests.TryGetValue(reservationId, out var original))
            {
                if (original != amount) throw new InvalidOperationException("Reservation retry content conflicts");
                return true;
            }
            if (session.ReservedStake > 0m && session.ReservationExpiresUtc <= DateTime.UtcNow)
                await ReleaseStakeCoreAsync(session, "expired");
            if (session.IsMachineClosed || await HasRecoverableRoundAsync(userId, machineId))
                throw new InvalidOperationException("Cannot reserve stake during an active round or closed session");
            var available = session.MachineCredits + session.ReservedStake;
            if (!machine.IsOpen || !MachineWagerRules.IsAllowedStake(machine, amount, available))
                throw new InvalidOperationException("Bet amount is outside machine limits or available credits");
            session.MachineCredits = available - amount;
            session.ReservedStake = amount;
            session.ReservationId = reservationId;
            session.ReservationRequests[reservationId] = amount;
            session.ReservationExpiresUtc = DateTime.UtcNow.AddMinutes(5);
            session.ReservationStatus = "reserved";
            session.LastUpdatedUtc = DateTime.UtcNow;
            await store.UpdateMachineSessionAsync(session);
            await store.AdvanceCabinetStateCursorAsync(userId, machineId);
            InvalidateCaches(userId, machineId);
            return true;
        });

	public async Task<MachineSessionDto> GetMachineSessionAsync(Guid userId, int machineId, CancellationToken cancellationToken)
	{
		var cachedSession = await stateCache.GetMachineSessionAsync(userId, machineId);
		if (cachedSession is not null && !IsStaleZeroCreditSession(cachedSession)
            && !(cachedSession.ReservationExpiresUtc <= DateTime.UtcNow))
			return cachedSession;

		if (cachedSession is not null)
		{
			InvalidateCaches(userId, machineId);
		}

		await ReleaseStakeAsync(userId, machineId, null, expiredOnly: true, cancellationToken);
		var dto = await store.ExecuteAtomicallyAsync(async () =>
		{
			var profile = await RequireProfileAsync(userId);
			await RequireMachineAsync(machineId);
			var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: true);
			return await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);
		}, cancellationToken);
		stateCache.SetMachineSession(userId, machineId, dto);
		return dto;
	}

	public Task<MachineSessionDto> CashInAsync(Guid userId, int machineId, decimal amount, CancellationToken cancellationToken)
		=> WithSessionGateAsync(userId, machineId, cancellationToken,
			() => CashInCoreAsync(userId, machineId, amount, cancellationToken));

	private async Task<MachineSessionDto> CashInCoreAsync(Guid userId, int machineId, decimal amount, CancellationToken cancellationToken)
	{
		var profile = await RequireProfileAsync(userId);
		var machine = await RequireMachineAsync(machineId);
		var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: true);

		if (amount <= 0)
			throw new InvalidOperationException("Cash in amount must be positive");
		if (session.IsMachineClosed)
			throw new InvalidOperationException("Machine is closed - cash out to wallet before continuing");
		var totalAvailable = profile.WalletBalance + profile.Credit;
		if (totalAvailable <= 0)
			throw new InvalidOperationException("Insufficient wallet balance");
		// Allow any positive amount up to the player's total available balance.
		// If the player has less than the standard increment, deposit whatever they have.
		if (amount > totalAvailable)
			throw new InvalidOperationException("Insufficient wallet balance");
		// Only enforce session cap if it would not prevent the player from depositing
		// their entire remaining balance (last-deposit allowance).
		if (session.TotalCashIn + amount > MaxSessionCashIn && amount < totalAvailable)
			throw new InvalidOperationException("Maximum session cash-in is 1,000,000");

		var fromCredit = Math.Min(profile.Credit, amount);
		var fromBalance = amount - fromCredit;
		profile.Credit -= fromCredit;
		profile.WalletBalance -= fromBalance;
		session.MachineCredits += amount;
		session.TotalCashIn += amount;
		session.LastUpdatedUtc = DateTime.UtcNow;
		session.IsMachineClosed = session.MachineCredits >= machine.CloseThreshold;

		await store.UpdateMachineSessionAsync(session);

		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = -amount,
			TransactionType = "MachineCashIn",
			ReferenceId = $"machine:{machineId}:cashin",
			BalanceAfter = profile.WalletBalance,
			CreatedUtc = DateTime.UtcNow
		});

		await store.UpdateProfileAsync(profile);

		stateCache.InvalidateActiveRound(userId, machineId);
		stateCache.InvalidateMachineSession(userId, machineId);
		return await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);
	}

	public Task<MachineSessionDto> CashOutAsync(Guid userId, int machineId, CancellationToken cancellationToken, bool bypassRules = false)
		=> WithSessionGateAsync(userId, machineId, cancellationToken,
			() => CashOutCoreAsync(userId, machineId, cancellationToken, bypassRules), enforceSeat: !bypassRules);

	private async Task<MachineSessionDto> CashOutCoreAsync(Guid userId, int machineId, CancellationToken cancellationToken, bool bypassRules)
	{
		var profile = await RequireProfileAsync(userId);
		var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: false);

        var latestRound = await store.GetLatestRoundAsync(userId, machineId);
        if (session.MachineCredits + session.ReservedStake <= 0m && !IsRoundRecoverable(latestRound))
            return await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);

        if (!bypassRules)
        {
            if (IsRoundRecoverable(latestRound))
                throw new InvalidOperationException("Finish and collect the active round before cashing out");
            if (!CanCashOut(session))
                throw new InvalidOperationException("Cash out is only available when the machine is closed or credits reach the 2x session threshold");
            if (session.MachineCredits + session.ReservedStake < profile.MinimumOut)
                throw new InvalidOperationException($"Minimum cash-out threshold is {profile.MinimumOut:N0} credits");
        }

        await ReleaseStakeCoreAsync(session, "cashout");
        if (latestRound is { IsCompleted: false })
        {
            var held = latestRound.CleanRoomState?.Held
                .Select((value, index) => (value, index))
                .Where(slot => slot.value)
                .Select(slot => slot.index).ToArray() ?? [];
            await DrawCoreAsync(userId, new DrawRequest(latestRound.RoundId, held), cancellationToken);
            latestRound = await store.GetRoundAsync(latestRound.RoundId);
        }
        if (latestRound is { OutstandingAward: > 0m })
        {
            await FinalizeDoubleUpAsync(latestRound, session, (int)latestRound.OutstandingAward);
            session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: false);
        }
        if (session.MachineCredits <= 0m)
            return await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);

		var amount = session.MachineCredits;
		profile.WalletBalance += amount;
		session.MachineCredits = 0m;
		session.TotalCashIn = 0m;
		session.IsMachineClosed = false;
		session.LastUpdatedUtc = DateTime.UtcNow;

		await store.UpdateMachineSessionAsync(session);
		await store.UpdateProfileAsync(profile);

		await store.AddWalletLedgerEntryAsync(new WalletLedgerEntry
		{
			UserId = userId,
			Amount = amount,
			TransactionType = "MachineCashOut",
			ReferenceId = $"machine:{machineId}:cashout",
			BalanceAfter = profile.WalletBalance,
			CreatedUtc = DateTime.UtcNow
		});

		stateCache.InvalidateActiveRound(userId, machineId);
		stateCache.InvalidateMachineSession(userId, machineId);
		return await ToMachineSessionDtoAsync(userId, session, profile.WalletBalance);
	}

	private async Task<MachineSessionState> RequireMachineSessionAsync(Guid userId, int machineId, bool createIfMissing)
	{
		var machine = await store.GetMachineAsync(machineId);
		var closeThreshold = machine?.CloseThreshold ?? EngineCfg.CloseThreshold;
		var session = await store.GetMachineSessionAsync(userId, machineId);
		if (session != null)
		{
			var preserveFundedHand = session.MachineCredits <= 0m && session.ReservedStake <= 0m
				&& session.TotalCashIn > 0m && await HasRecoverableRoundAsync(userId, machineId);
			if (NormalizeMachineSession(session, closeThreshold, preserveFundedHand))
			{
				await store.UpdateMachineSessionAsync(session);
				InvalidateCaches(userId, machineId);
			}

			return session;
		}

		if (!createIfMissing) throw new KeyNotFoundException("Machine session not found");

		session = new MachineSessionState { UserId = userId, MachineId = machineId };
		await store.CreateMachineSessionAsync(session);
		return session;
	}

	private static bool NormalizeMachineSession(MachineSessionState session, decimal closeThreshold, bool preserveFundedHand)
	{
		var changed = false;

		if (session.MachineCredits <= 0m && session.ReservedStake <= 0m)
		{
			if (session.MachineCredits != 0m)
			{
				session.MachineCredits = 0m;
				changed = true;
			}

			if (session.TotalCashIn != 0m && !preserveFundedHand)
			{
				session.TotalCashIn = 0m;
				changed = true;
			}

			if (session.IsMachineClosed)
			{
				session.IsMachineClosed = false;
				changed = true;
			}
		}
		else if (!session.IsMachineClosed && session.MachineCredits >= closeThreshold)
		{
			session.IsMachineClosed = true;
			changed = true;
		}

		if (changed)
		{
			session.LastUpdatedUtc = DateTime.UtcNow;
		}

		return changed;
	}



	private async Task<MachineSessionDto> ToMachineSessionDtoAsync(Guid userId, MachineSessionState session, decimal walletBalance)
	{
		var canCashOut = !await HasRecoverableRoundAsync(userId, session.MachineId) && CanCashOut(session);

		// Attach transparency telemetry if available
		MachineTransparencyDto? transparency = null;
		try
		{
			var ledger = await RequireMachineLedgerAsync(session.MachineId);
			var policyState = BuildMachinePolicyState(ledger);
			var policyResolution = MachinePolicy.ResolvePolicy(policyState, 0UL); // Use zero seed for deterministic telemetry

			transparency = new MachineTransparencyDto(
				IsWarmupActive: policyResolution.Telemetry.IsWarmupActive,
				IsPityActive: policyResolution.Telemetry.IsPityActive,
				IsCrisisActive: policyResolution.Telemetry.IsCrisisActive,
				BaseScale: policyResolution.Telemetry.BaseScale,
				WarmupBias: policyResolution.Telemetry.WarmupBias,
				PityBoost: policyResolution.Telemetry.PityBoost,
				JackpotLeakAdjustment: policyResolution.Telemetry.JackpotLeakAdjustment,
				DoubleUpLeakAdjustment: policyResolution.Telemetry.DoubleUpLeakAdjustment,
				EffectiveScale: policyResolution.Telemetry.EffectiveScale,
				EnvelopeMode: policyResolution.Telemetry.EnvelopeMode.ToString(),
				RoundCount: policyResolution.Telemetry.RoundCount,
				ConsecutiveLosses: policyResolution.Telemetry.ConsecutiveLosses,
				RoundsSinceMediumWin: policyResolution.Telemetry.RoundsSinceMediumWin,
				ObservedRtp: policyResolution.Telemetry.ObservedRtp,
				TargetRtp: policyResolution.Telemetry.TargetRtp);
		}
		catch
		{
			// If we can't get transparency data, continue without it
		}

		return ToMachineSessionDto(session, walletBalance, canCashOut, transparency);
	}

	private async Task<bool> HasRecoverableRoundAsync(Guid userId, int machineId)
	{
		var round = await store.GetLatestRoundAsync(userId, machineId);
		return IsRoundRecoverable(round);
	}

	private static bool IsRoundRecoverable(GameRound? round)
	{
		if (round is null)
		{
			return false;
		}

		return !round.IsCompleted || round.OutstandingAward > 0m;
	}

	private static bool CanCashOut(MachineSessionState session)
	{
		if (session.IsMachineClosed)
		{
			return true;
		}

		return session.TotalCashIn > 0m && session.MachineCredits + session.ReservedStake >= session.TotalCashIn * 2m;
	}

	private static bool IsStaleZeroCreditSession(MachineSessionDto session)
		=> session.MachineCredits <= 0m && session.ReservedStake <= 0m
			&& (session.IsMachineClosed || session.TotalCashIn > 0m || session.CanCashOut || session.CashOutThreshold > 0m);

	private static MachineSessionDto ToMachineSessionDto(MachineSessionState session, decimal walletBalance, bool canCashOut, MachineTransparencyDto? transparency = null)
		=> new(session.SessionId, session.MachineId, session.MachineCredits, session.TotalCashIn, session.TotalCashIn * 2m, canCashOut, session.IsMachineClosed, walletBalance, transparency, session.ReservedStake, session.ReservationId, session.ReservationExpiresUtc);
}
