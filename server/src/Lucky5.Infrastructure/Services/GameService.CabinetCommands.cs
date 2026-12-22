namespace Lucky5.Infrastructure.Services;

using Lucky5.Application.Dtos;
using Lucky5.Domain.Entities;
using Lucky5.Domain.Game.CleanRoom;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lucky5.Application.Requests;

public sealed partial class GameService
{
	public Task<CabinetReplayDto> GetCabinetReplayAsync(Guid userId, int machineId, long lastStateVersion, long lastSequenceNumber, CancellationToken cancellationToken)
		=> store.ExecuteAtomicallyAsync(() => GetCabinetReplayCoreAsync(userId, machineId, lastStateVersion, lastSequenceNumber, cancellationToken), cancellationToken);

	private async Task<CabinetReplayDto> GetCabinetReplayCoreAsync(Guid userId, int machineId, long lastStateVersion, long lastSequenceNumber, CancellationToken cancellationToken)
	{
		if (lastStateVersion < 0 || lastSequenceNumber < 0)
		{
			var snapshot = await BuildRecoverySnapshotAsync(userId, machineId, "invalid_reconnect_cursor", cancellationToken);
			return new CabinetReplayDto(
				ReplayAvailable: false,
				RequiresFullSnapshot: true,
				FromSequenceNumber: Math.Max(0, lastSequenceNumber),
				ToSequenceNumber: snapshot.SequenceNumber,
				StateVersion: snapshot.StateVersion,
				SequenceNumber: snapshot.SequenceNumber,
				Events: [],
				Snapshot: snapshot,
				Error: new CabinetCommandErrorDto("INVALID_RECONNECT_CURSOR", "Reconnect cursors must be zero or greater.", false));
		}

		await RequireMachineAsync(machineId);
		var cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, machineId);
		if (lastSequenceNumber == cursor.SequenceNumber && lastStateVersion == cursor.StateVersion)
		{
			return new CabinetReplayDto(true, false, lastSequenceNumber, cursor.SequenceNumber, cursor.StateVersion, cursor.SequenceNumber, []);
		}

		if (lastSequenceNumber > cursor.SequenceNumber || lastStateVersion > cursor.StateVersion)
		{
			var snapshot = await BuildRecoverySnapshotAsync(userId, machineId, "client_cursor_ahead_of_server", cancellationToken);
			return new CabinetReplayDto(
				ReplayAvailable: false,
				RequiresFullSnapshot: true,
				FromSequenceNumber: lastSequenceNumber,
				ToSequenceNumber: cursor.SequenceNumber,
				StateVersion: cursor.StateVersion,
				SequenceNumber: cursor.SequenceNumber,
				Events: [],
				Snapshot: snapshot,
				Error: new CabinetCommandErrorDto("REPLAY_GAP", "Client reconnect cursor is ahead of the authoritative server cursor. Apply the returned snapshot.", false));
		}

		var records = await store.GetCabinetEventRecordsAfterAsync(userId, machineId, lastSequenceNumber, CabinetReplayMaxEvents);
		var ordered = records.OrderBy(record => record.SequenceNumber).ToArray();
		if (!IsContiguousReplay(ordered, lastSequenceNumber, cursor.SequenceNumber))
		{
			var snapshot = await BuildRecoverySnapshotAsync(userId, machineId, "replay_gap", cancellationToken);
			return new CabinetReplayDto(
				ReplayAvailable: false,
				RequiresFullSnapshot: true,
				FromSequenceNumber: lastSequenceNumber,
				ToSequenceNumber: cursor.SequenceNumber,
				StateVersion: cursor.StateVersion,
				SequenceNumber: cursor.SequenceNumber,
				Events: [],
				Snapshot: snapshot,
				Error: new CabinetCommandErrorDto("REPLAY_GAP", "A contiguous replay range is not available. Apply the returned snapshot before enabling cabinet commands.", false));
		}

		var events = ordered.Select(ToCabinetEventDto).ToArray();
		return new CabinetReplayDto(true, false, lastSequenceNumber, cursor.SequenceNumber, cursor.StateVersion, cursor.SequenceNumber, events);
	}

	private Task<CabinetSnapshotDto> BuildRecoverySnapshotAsync(Guid userId, int machineId, string reason, CancellationToken cancellationToken)
		=> BuildCabinetSnapshotAsync(userId, machineId, reason, cancellationToken);

	private async Task<CabinetSnapshotDto> BuildCabinetSnapshotAsync(Guid userId, int machineId, string? recoveryReason, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var machine = await RequireMachineAsync(machineId);
		var profile = await RequireProfileAsync(userId);
		var session = await RequireMachineSessionAsync(userId, machineId, createIfMissing: true);
		var ledger = await RequireMachineLedgerAsync(machineId);
		var latestRound = await store.GetLatestRoundAsync(userId, machineId);
		var cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, machineId);
		return BuildCabinetSnapshot(userId, machine, profile, session, ledger, ProjectActiveRound(latestRound),
			latestRound?.BetAmount ?? 0m, cursor,
			DateTime.UtcNow, requiresFullSnapshot: recoveryReason is not null, recoveryReason: recoveryReason ?? string.Empty);
	}

	private static bool IsContiguousReplay(IReadOnlyList<CabinetEventRecord> records, long lastSequenceNumber, long currentSequenceNumber)
	{
		if (currentSequenceNumber == lastSequenceNumber)
		{
			return true;
		}

		if (records.Count == 0 || records[0].SequenceNumber != lastSequenceNumber + 1)
		{
			return false;
		}

		var expected = lastSequenceNumber + 1;
		foreach (var record in records)
		{
			if (record.SequenceNumber != expected)
			{
				return false;
			}

			expected++;
		}

		return records[^1].SequenceNumber == currentSequenceNumber;
	}

	private static CabinetEventDto ToCabinetEventDto(CabinetEventRecord record)
	{
		var payload = JsonSerializer.Deserialize<Dictionary<string, object?>>(record.PayloadJson, CabinetJsonOptions)
			?? new Dictionary<string, object?>();

		return new CabinetEventDto(
			MessageType: "cabinet_event",
			SchemaVersion: CabinetSchemaVersion,
			EventId: record.EventId,
			EventType: record.EventType,
			StateVersion: record.StateVersion,
			Payload: payload,
			SequenceNumber: record.SequenceNumber,
			ServerTimeUtc: record.CreatedUtc);
	}

	public async Task<CabinetCommandResultDto> SubmitCabinetCommandAsync(Guid userId, CabinetCommandDto command, CancellationToken cancellationToken)
	{
		if (command is null)
			throw new ArgumentNullException(nameof(command));

		command = NormalizeCabinetCommandEnvelope(command);
		var lockKey = BuildCabinetCommandLockKey(userId, command.MachineId);
		var commandLock = CabinetCommandLocks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
		await commandLock.WaitAsync(cancellationToken);

        try
        {
            using var span = CabinetCommandTelemetry.Traces.StartActivity("cabinet.command");
            var started = Stopwatch.GetTimestamp();
            // EfCoreDataStore already retries serializable conflicts internally; keep an outer bounded
            // retry for non-EF stores and always convert exhausted concurrency conflicts into 409 stale_state.
            var maxTransientRetries = store.UsesDurableSeats ? 2 : 3;
            CabinetCommandResultDto? result = null;
            for (var attempt = 0; attempt < maxTransientRetries; attempt++)
            {
                try
                {
                    result = await store.ExecuteAtomicallyAsync(
                        () => SubmitCabinetCommandCoreAsync(userId, command, cancellationToken), cancellationToken);
                    break;
                }
                catch (Exception ex) when (store.IsConcurrentWrite(ex))
                {
                    if (attempt + 1 >= maxTransientRetries)
                    {
                        break;
                    }
                    var backoffMs = 15 * (attempt + 1);
                    await Task.Delay(backoffMs, cancellationToken);
                }
            }
            result ??= await BuildCabinetCommandRejectionAsync(
                userId,
                command,
                "stale_state",
                new CabinetCommandErrorDto("CONCURRENT_WRITE_CONFLICT", "Cabinet state changed concurrently. Apply the returned snapshot before retrying.", true),
                includeSnapshot: true,
                cancellationToken);
            CabinetCommandTelemetry.Record(span, command, result, started);
            return result;
        }
        finally
        {
            commandLock.Release();
        }
    }

    private async Task<CabinetCommandResultDto> SubmitCabinetCommandCoreAsync(
        Guid userId, CabinetCommandDto command, CancellationToken cancellationToken)
    {
			if (!TryValidateCabinetCommand(command, out var validationError))
			{
				return await BuildCabinetCommandRejectionAsync(userId, command, "invalid", validationError!, includeSnapshot: false, cancellationToken);
			}

			var requestHash = ComputeCabinetCommandHash(command);
			var existing = await store.GetCabinetCommandRecordAsync(userId, command.CommandId, command.IdempotencyKey);
			if (existing is not null)
			{
				if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
				{
					return await BuildCabinetCommandRejectionAsync(
						userId,
						command,
						"rejected",
						new CabinetCommandErrorDto("IDEMPOTENCY_CONFLICT", "The command id or idempotency key was already used with different command content.", false),
						includeSnapshot: true,
						cancellationToken);
				}

				var cached = JsonSerializer.Deserialize<CabinetCommandResultDto>(existing.ResultJson, CabinetJsonOptions);
				if (cached is null)
				{
					return await BuildCabinetCommandRejectionAsync(
						userId,
						command,
						"requires_snapshot",
						new CabinetCommandErrorDto("COMMAND_REPLAY_UNAVAILABLE", "The cached command result could not be replayed; apply the returned snapshot before retrying with a new command.", false),
						includeSnapshot: true,
						cancellationToken);
				}

				if (!cached.Accepted && cached.Status is "stale_state" or "conflict")
				{
					var freshSnapshot = command.MachineId > 0
						? await GetCabinetSnapshotAsync(userId, command.MachineId, cancellationToken)
						: cached.Snapshot;
					return cached with
					{
						Status = "duplicate",
						StateVersion = freshSnapshot?.StateVersion ?? cached.StateVersion,
						SequenceNumber = freshSnapshot?.SequenceNumber ?? cached.SequenceNumber,
						Snapshot = freshSnapshot ?? cached.Snapshot,
						ServerTimeUtc = DateTime.UtcNow
					};
				}

				return cached with
				{
					Status = "duplicate",
					ServerTimeUtc = DateTime.UtcNow
				};
			}

			var currentCursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, command.MachineId);
			if (RequiresExpectedStateVersion(command.CommandType) && command.ExpectedStateVersion != currentCursor.StateVersion)
			{
				var stale = await BuildCabinetCommandRejectionAsync(
					userId,
					command,
					"stale_state",
					new CabinetCommandErrorDto("STALE_STATE", "Command expected a stale cabinet state version. Apply the returned snapshot and issue a new command.", false),
					includeSnapshot: true,
					cancellationToken);

				await SaveCabinetCommandRecordAsync(userId, command, requestHash, stale);
				return stale;
			}

			var sessionMismatch = await HasCabinetSessionMismatchAsync(userId, command);
			if (sessionMismatch)
			{
				var rejected = await BuildCabinetCommandRejectionAsync(
					userId,
					command,
					"stale_state",
					new CabinetCommandErrorDto("SESSION_MISMATCH", "Command session does not match the authoritative machine session. Apply the returned snapshot before issuing a new command.", false),
					includeSnapshot: true,
					cancellationToken);

				await SaveCabinetCommandRecordAsync(userId, command, requestHash, rejected);
				return rejected;
			}

			try
			{
				var roundConflict = await DetectCabinetRoundConflictAsync(userId, command, cancellationToken);
				if (roundConflict is not null)
				{
					var staleRound = await BuildCabinetCommandRejectionAsync(
						userId,
						command,
						"stale_state",
						roundConflict,
						includeSnapshot: true,
						cancellationToken);

					await SaveCabinetCommandRecordAsync(userId, command, requestHash, staleRound);
					return staleRound;
				}

				return await store.ExecuteAtomicallyAsync(async () =>
				{
				var previousCursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, command.MachineId);
				var previousVersion = previousCursor.StateVersion;
				if (store.UsesDurableSeats && MutatesCabinetState(command.CommandType)
                    && (await store.GetSeatAsync(command.MachineId) is not { } seat || seat.UserId != userId
                        || seat.ExpiresUtc <= DateTime.UtcNow))
                    throw new InvalidOperationException("Join the active machine seat before playing");
                var actionResult = await ExecuteCabinetCommandAsync(userId, command, cancellationToken);
				var mutatesCabinetState = MutatesCabinetState(command.CommandType);
				CabinetStateCursor cursor;
				if (mutatesCabinetState)
				{
					cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, command.MachineId);
					if (cursor.StateVersion == previousVersion)
					{
						cursor = await store.AdvanceCabinetStateCursorAsync(userId, command.MachineId);
					}
				}
				else
				{
					cursor = await store.GetOrInitializeCabinetStateCursorAsync(userId, command.MachineId);
				}

				var snapshot = await GetCabinetSnapshotAsync(userId, command.MachineId, cancellationToken);
				var cabinetEvent = mutatesCabinetState ? await SaveCabinetEventAsync(userId, command, snapshot) : null;
				var accepted = new CabinetCommandResultDto(
					MessageType: "cabinet_command_result",
					SchemaVersion: CabinetSchemaVersion,
					CommandId: command.CommandId,
					IdempotencyKey: command.IdempotencyKey,
					Accepted: true,
					Status: "accepted",
					StateVersion: cursor.StateVersion,
					SequenceNumber: cursor.SequenceNumber,
					ServerTimeUtc: DateTime.UtcNow,
					Snapshot: snapshot,
					Event: cabinetEvent,
					Error: null,
                    ActionResult: actionResult);

				await SaveCabinetCommandRecordAsync(userId, command, requestHash, accepted);
				return accepted;
				}, cancellationToken);
			}
			catch (Exception ex) when (ex is (InvalidOperationException or ArgumentException or KeyNotFoundException)
				&& !store.IsConcurrentWrite(ex))
			{
				var rejected = await BuildCabinetCommandRejectionAsync(
					userId,
					command,
					"rejected",
					new CabinetCommandErrorDto("COMMAND_REJECTED", ex.Message, false),
					includeSnapshot: true,
					cancellationToken);

				await SaveCabinetCommandRecordAsync(userId, command, requestHash, rejected);
				return rejected;
			}
    }

	private static bool TryValidateCabinetCommand(CabinetCommandDto command, out CabinetCommandErrorDto? error)
	{
		error = null;

		if (!string.IsNullOrWhiteSpace(command.MessageType)
			&& !string.Equals(command.MessageType, "cabinet_command", StringComparison.OrdinalIgnoreCase))
		{
			error = new CabinetCommandErrorDto("INVALID_MESSAGE_TYPE", "Cabinet commands must use message_type 'cabinet_command'.", false);
			return false;
		}

		if (string.IsNullOrWhiteSpace(command.SchemaVersion) || !IsSupportedCabinetSchemaVersion(command.SchemaVersion))
		{
			error = new CabinetCommandErrorDto("INVALID_SCHEMA_VERSION", "Cabinet command schema_version must be 'cabinet.v1'.", false);
			return false;
		}

		if (command.CommandId == Guid.Empty)
		{
			error = new CabinetCommandErrorDto("INVALID_COMMAND_ID", "Cabinet command_id must be a non-empty UUID.", false);
			return false;
		}

		if (command.CabinetId.HasValue && command.CabinetId.Value <= 0)
		{
			error = new CabinetCommandErrorDto("INVALID_CABINET_ID", "Cabinet command cabinet_id must be greater than zero when provided.", false);
			return false;
		}

		if (command.MachineId <= 0)
		{
			error = new CabinetCommandErrorDto("INVALID_MACHINE", "Cabinet command machine_id must be greater than zero.", false);
			return false;
		}

		if (command.CabinetId.HasValue && command.CabinetId.Value != command.MachineId)
		{
			error = new CabinetCommandErrorDto("INVALID_CABINET_ID", "Cabinet command cabinet_id must match machine_id.", false);
			return false;
		}

		if (command.RoundId.HasValue && command.RoundId.Value == Guid.Empty)
		{
			error = new CabinetCommandErrorDto("INVALID_ROUND_ID", "Cabinet command round_id must be a non-empty UUID when provided.", false);
			return false;
		}

		if (string.IsNullOrWhiteSpace(command.IdempotencyKey)
			|| command.IdempotencyKey.Length < 8
			|| command.IdempotencyKey.Length > 128)
		{
			error = new CabinetCommandErrorDto("INVALID_IDEMPOTENCY_KEY", "Cabinet command idempotency_key must be 8 to 128 characters.", false);
			return false;
		}

		if (command.ExpectedStateVersion < 0)
		{
			error = new CabinetCommandErrorDto("INVALID_STATE_VERSION", "Cabinet command expected_state_version must be zero or greater.", false);
			return false;
		}

		if (command.ClientSequenceNumber < 0)
		{
			error = new CabinetCommandErrorDto("INVALID_CLIENT_SEQUENCE", "Cabinet command client_sequence_number must be zero or greater.", false);
			return false;
		}

		if (string.IsNullOrWhiteSpace(command.CommandType) || !IsKnownCabinetCommandType(command.CommandType))
		{
			error = new CabinetCommandErrorDto("INVALID_COMMAND_TYPE", $"Unsupported cabinet command_type '{command.CommandType}'.", false);
			return false;
		}

		if (command.Payload is null)
		{
			error = new CabinetCommandErrorDto("INVALID_PAYLOAD", "Cabinet command payload is required.", false);
			return false;
		}

		return true;
	}

	private async Task<bool> HasCabinetSessionMismatchAsync(Guid userId, CabinetCommandDto command)
	{
		if (command.SessionId is null)
		{
			return false;
		}

		var session = await store.GetMachineSessionAsync(userId, command.MachineId);
		return session is not null && session.SessionId != command.SessionId.Value;
	}

	private static CabinetCommandDto NormalizeCabinetCommandEnvelope(CabinetCommandDto command)
	{
		if (command.MachineId > 0 || !command.CabinetId.HasValue || command.CabinetId.Value <= 0)
		{
			return command;
		}
		return command with { MachineId = command.CabinetId.Value };
	}

	private static bool TryReadOptionalGuidPayload(IReadOnlyDictionary<string, object?>? payload, string key, out Guid value, out bool malformed)
	{
		value = Guid.Empty;
		malformed = false;
		if (payload is null || !payload.TryGetValue(key, out var raw))
			return false;
		if (raw is null)
		{
			malformed = true;
			return false;
		}
		if (raw is Guid g && g != Guid.Empty) { value = g; return true; }
		if (raw is string s && Guid.TryParse(s, out var parsed) && parsed != Guid.Empty) { value = parsed; return true; }
		if (raw is JsonElement el && el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var jsonGuid) && jsonGuid != Guid.Empty)
		{
			value = jsonGuid;
			return true;
		}
		malformed = true;
		return false;
	}

	private static Guid? ResolveCommandRoundId(CabinetCommandDto command)
	{
		if (command.RoundId.HasValue && command.RoundId.Value != Guid.Empty)
			return command.RoundId.Value;
		if (command.Payload is not null && command.Payload.TryGetValue("round_id", out var raw) && raw is not null)
		{
			if (raw is Guid g && g != Guid.Empty) return g;
			if (raw is string s && Guid.TryParse(s, out var parsed) && parsed != Guid.Empty) return parsed;
			if (raw is JsonElement el && el.ValueKind == JsonValueKind.String && Guid.TryParse(el.GetString(), out var jsonGuid) && jsonGuid != Guid.Empty)
				return jsonGuid;
		}
		return null;
	}

	private async Task<CabinetCommandErrorDto?> DetectCabinetRoundConflictAsync(Guid userId, CabinetCommandDto command, CancellationToken cancellationToken)
	{
		var type = NormalizeCabinetCommandType(command.CommandType);
		var envelopeRoundId = command.RoundId;
		var payloadRoundId = command.Payload is not null && command.Payload.ContainsKey("round_id")
			? ResolveCommandRoundId(command with { RoundId = null })
			: null;
		if (envelopeRoundId.HasValue && payloadRoundId.HasValue && envelopeRoundId.Value != payloadRoundId.Value)
		{
			return new CabinetCommandErrorDto(
				"ROUND_CONFLICT",
				"Command round_id conflicts with payload round_id. Apply the returned snapshot before retrying.",
				false);
		}

		var targetRoundId = envelopeRoundId ?? payloadRoundId;
		var latestRound = await store.GetLatestRoundAsync(userId, command.MachineId);
		var activeRound = IsRoundRecoverable(latestRound) ? latestRound : null;

		if (type is "hold" or "clear_holds" or "draw")
		{
			if (activeRound is null || activeRound.IsCompleted || activeRound.CleanRoomState is not { Phase: RoundPhase.Dealt })
			{
				return new CabinetCommandErrorDto(
					"ROUND_CONFLICT",
					"The hand is no longer in the hold phase. Apply the returned snapshot before continuing.",
					false);
			}
			if (targetRoundId.HasValue && activeRound.RoundId != targetRoundId.Value)
			{
				return new CabinetCommandErrorDto(
					"ROUND_CONFLICT",
					"Command targets a stale round. Apply the returned snapshot before continuing.",
					false);
			}
		}
		else if (type is "deal" or "repeat_deal" or "reserve_stake" or "cancel_stake")
		{
			var hasReservationId = TryReadOptionalGuidPayload(command.Payload, "reservation_id", out var requestedReservation, out var malformedReservation);
			if (malformedReservation)
			{
				throw new InvalidOperationException("Cabinet command payload 'reservation_id' must be a UUID value.");
			}
			if (type == "deal" && hasReservationId)
			{
				var session = await store.GetMachineSessionAsync(userId, command.MachineId);
				// Preserve consumed-reservation replay semantics handled by DealWithSessionGateAsync.
				if (session is not null && session.ReservationDealResults.ContainsKey(requestedReservation))
				{
					return null;
				}
			}
			if (activeRound is not null)
			{
				return new CabinetCommandErrorDto(
					"ROUND_CONFLICT",
					"An active round is already in progress on this cabinet. Apply the returned snapshot before dealing or betting.",
					false);
			}
			if (type is "deal" or "cancel_stake" && hasReservationId)
			{
				var session = await store.GetMachineSessionAsync(userId, command.MachineId);
				if (session is not null)
				{
					var isExpired = session.ReservedStake > 0m && session.ReservationExpiresUtc <= DateTime.UtcNow;
					if (isExpired)
					{
						await ReleaseStakeAsync(userId, command.MachineId, null, expiredOnly: true, cancellationToken);
						return new CabinetCommandErrorDto(
							"RESERVATION_CONFLICT",
							"Stake reservation changed or expired in another session. Apply the returned snapshot before retrying.",
							false);
					}
					if (session.ReservedStake <= 0m
						|| (session.ReservationId != requestedReservation
							&& !session.ReservationDealResults.ContainsKey(requestedReservation)))
					{
						return new CabinetCommandErrorDto(
							"RESERVATION_CONFLICT",
							"Stake reservation changed or expired in another session. Apply the returned snapshot before retrying.",
							false);
					}
				}
			}
		}
		else if (type is "double_up_start" or "double_up_guess" or "double_up_switch" or "swap_double_up_card" or "take_half" or "take_score")
		{
			if (activeRound is null)
			{
				return new CabinetCommandErrorDto(
					"ROUND_CONFLICT",
					"No active winning round is open on this cabinet. Apply the returned snapshot.",
					false);
			}
			if (targetRoundId.HasValue && activeRound is not null && activeRound.RoundId != targetRoundId.Value)
			{
				return new CabinetCommandErrorDto(
					"ROUND_CONFLICT",
					"Command targets a different round than the authoritative cabinet round. Apply the returned snapshot.",
					false);
			}
		}

		return null;
	}

	private async Task<object?> ExecuteCabinetCommandAsync(Guid userId, CabinetCommandDto command, CancellationToken cancellationToken)
	{
		var type = NormalizeCabinetCommandType(command.CommandType);
        var effectiveRoundId = ResolveCommandRoundId(command);
        if (effectiveRoundId.HasValue)
        {
            var round = await store.GetRoundAsync(effectiveRoundId.Value);
            if (round is null || round.UserId != userId || round.MachineId != command.MachineId)
                throw new KeyNotFoundException("Round not found for user and machine");
        }
		switch (type)
		{
			case "cash_in":
				return await CashInAsync(userId, command.MachineId, GetRequiredDecimalPayload(command.Payload, "amount"), cancellationToken);

			case "cash_out":
				return await CashOutAsync(userId, command.MachineId, cancellationToken);

            case "reserve_stake":
                await ReserveStakeAsync(userId, command.MachineId, GetRequiredDecimalPayload(command.Payload, "bet_amount"), command.CommandId, cancellationToken);
                return null;
            case "cancel_stake":
                await ReleaseStakeAsync(userId, command.MachineId, GetRequiredGuidPayload(command.Payload, "reservation_id"), false, cancellationToken);
                return null;
			case "deal":
			{
				var reservationId = command.Payload.ContainsKey("reservation_id")
					? GetRequiredGuidPayload(command.Payload, "reservation_id") : (Guid?)null;
				var request = new DealRequest(command.MachineId, GetRequiredDecimalPayload(command.Payload, "bet_amount"), reservationId);
				return await DealWithSessionGateAsync(userId, request, RequestsAdvisedHolds(command.Payload), cancellationToken);
			}

			case "repeat_deal":
				return await RepeatDealAsync(userId, command.MachineId, GetRequiredDecimalPayload(command.Payload, "bet_amount"),
					RequestsAdvisedHolds(command.Payload), cancellationToken);

			case "draw":
				return await DrawAsync(userId, new DrawRequest(GetRequiredGuidPayload(command.Payload, "round_id"), GetRequiredIntArrayPayload(command.Payload, "hold_indexes")), cancellationToken);

			case "double_up_start":
				return await StartDoubleUpAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), cancellationToken);

			case "double_up_guess":
				return await GuessDoubleUpAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), GetRequiredStringPayload(command.Payload, "guess"), cancellationToken);

			case "double_up_switch":
				return await SwitchDealerAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), cancellationToken);

			case "swap_double_up_card":
				// Legacy alias: this IS the dealer-switch action used by older clients.
				return await SwitchDealerAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), cancellationToken);
			case "swap_challenger_card":
				return await SwapDoubleUpCardAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), GetRequiredIntPayload(command.Payload, "swap_position"), cancellationToken);

			case "take_half":
				// Older envelopes can still act on step 0. They cannot authorize a later step.
				var expectedRoundIndex = command.Payload.ContainsKey("expected_round_index")
					? GetRequiredIntPayload(command.Payload, "expected_round_index") : 0;
				return await TakeHalfAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), cancellationToken, expectedRoundIndex);

			case "take_score":
				return await CashoutDoubleUpAsync(userId, GetRequiredGuidPayload(command.Payload, "round_id"), cancellationToken);

			case "jackpot_rank_change":
				return await ChangeCabinetJackpotRankAsync(userId, command.MachineId, GetRequiredIntPayload(command.Payload, "rank"), cancellationToken);

			case "reset_machine":
				return await ResetMachineAsync(userId, command.MachineId, cancellationToken);

			case "join_machine":
				await GetMachineSessionAsync(userId, command.MachineId, cancellationToken);
				return null;

            case "hold":
            case "clear_holds":
                await SaveHoldMaskAsync(userId, command.MachineId, GetRequiredGuidPayload(command.Payload, "round_id"),
                    type == "clear_holds" ? [] : GetRequiredIntArrayPayload(command.Payload, "hold_indexes"), cancellationToken);
                return null;
            case "bet_change":
				await RequireMachineAsync(command.MachineId);
				return null;

			case "leave_machine":
                await ReleaseStakeAsync(userId, command.MachineId, null, false, cancellationToken);
                return null;
			case "heartbeat":
			case "reconnect_sync":
				await RequireMachineAsync(command.MachineId);
				return null;

			default:
				throw new InvalidOperationException($"Cabinet command '{command.CommandType}' is not yet backed by an authoritative server action.");
		}
	}

    private static bool RequestsAdvisedHolds(IReadOnlyDictionary<string, object?> payload)
        => payload.TryGetValue("initialize_advised_holds", out var value)
            && (value is true || value is JsonElement { ValueKind: JsonValueKind.True });

    private static bool[] BuildHoldMask(int[] indexes)
        => Enumerable.Range(0, 5).Select(indexes.Contains).ToArray();

    private Task<bool> SaveHoldMaskAsync(Guid userId, int machineId, Guid roundId, int[] indexes, CancellationToken cancellationToken)
        => WithSessionGateAsync(userId, machineId, cancellationToken, async () =>
        {
            var round = await store.GetRoundAsync(roundId);
            if (round is null || round.UserId != userId || round.MachineId != machineId
                || round.IsCompleted || round.CleanRoomState is not { Phase: RoundPhase.Dealt } state)
                throw new InvalidOperationException("Holds can only be set on the active dealt hand");
            if (indexes.Any(index => index is < 0 or > 4))
                throw new ArgumentException("Hold indexes must be between zero and four");
            var mask = BuildHoldMask(indexes);
            round.CleanRoomState = FiveCardDrawEngine.Reduce(state, new RoundAction(RoundActionKind.SetHoldMask, HoldMask: mask));
            await store.SaveRoundAsync(round);
            InvalidateCaches(userId, machineId);
            return true;
        });

	private async Task<CabinetCommandResultDto> BuildCabinetCommandRejectionAsync(
		Guid userId,
		CabinetCommandDto command,
		string status,
		CabinetCommandErrorDto error,
		bool includeSnapshot,
		CancellationToken cancellationToken)
	{
		var cursor = await GetCabinetCursorOrDefaultAsync(userId, command.MachineId);
		CabinetSnapshotDto? snapshot = null;
		if (includeSnapshot && command.MachineId > 0)
		{
			try
			{
				snapshot = await GetCabinetSnapshotAsync(userId, command.MachineId, cancellationToken);
				cursor = new CabinetStateCursor
				{
					UserId = userId,
					MachineId = command.MachineId,
					StateVersion = snapshot.StateVersion,
					SequenceNumber = snapshot.SequenceNumber
				};
			}
			catch
			{
				snapshot = null;
			}
		}

		return new CabinetCommandResultDto(
			MessageType: "cabinet_command_result",
			SchemaVersion: CabinetSchemaVersion,
			CommandId: command.CommandId,
			IdempotencyKey: command.IdempotencyKey ?? string.Empty,
			Accepted: false,
			Status: status,
			StateVersion: cursor.StateVersion,
			SequenceNumber: cursor.SequenceNumber,
			ServerTimeUtc: DateTime.UtcNow,
			Snapshot: snapshot,
			Event: null,
			Error: error);
	}

	private async Task SaveCabinetCommandRecordAsync(Guid userId, CabinetCommandDto command, string requestHash, CabinetCommandResultDto result)
	{
		await store.SaveCabinetCommandRecordAsync(new CabinetCommandRecord
		{
			UserId = userId,
			CommandId = command.CommandId,
			IdempotencyKey = command.IdempotencyKey,
			RequestHash = requestHash,
			CommandType = NormalizeCabinetCommandType(command.CommandType),
			MachineId = command.MachineId,
			SessionId = command.SessionId,
			ExpectedStateVersion = command.ExpectedStateVersion,
			Accepted = result.Accepted,
			Status = result.Status,
			StateVersion = result.StateVersion,
			SequenceNumber = result.SequenceNumber,
			ResultJson = JsonSerializer.Serialize(result, CabinetJsonOptions),
			CreatedUtc = DateTime.UtcNow,
			CompletedUtc = DateTime.UtcNow
		});
	}

	private async Task<CabinetEventDto> SaveCabinetEventAsync(Guid userId, CabinetCommandDto command, CabinetSnapshotDto snapshot)
	{
		var payload = BuildCabinetEventPayload(command.CommandType, snapshot);
		var payloadJson = JsonSerializer.Serialize(payload, CabinetJsonOptions);
		var record = new CabinetEventRecord
		{
			UserId = userId,
			MachineId = command.MachineId,
			EventType = ResolveCabinetEventType(command.CommandType),
			StateVersion = snapshot.StateVersion,
			SequenceNumber = snapshot.SequenceNumber,
			PayloadJson = payloadJson,
			CreatedUtc = snapshot.ServerTimeUtc
		};

		await store.SaveCabinetEventRecordAsync(record);
		return ToCabinetEventDto(record);
	}

	private async Task<CabinetStateCursor> GetCabinetCursorOrDefaultAsync(Guid userId, int machineId)
	{
		if (machineId <= 0)
		{
			return new CabinetStateCursor { UserId = userId, MachineId = machineId };
		}

		return await store.GetOrInitializeCabinetStateCursorAsync(userId, machineId);
	}

	private static string ComputeCabinetCommandHash(CabinetCommandDto command)
	{
		var canonical = new SortedDictionary<string, object?>(StringComparer.Ordinal)
		{
			["schema_version"] = NormalizeCabinetSchemaVersion(command.SchemaVersion),
			["command_id"] = command.CommandId.ToString("D"),
			["command_type"] = NormalizeCabinetCommandType(command.CommandType),
			["session_id"] = command.SessionId?.ToString("D"),
			["machine_id"] = command.MachineId,
			["round_id"] = command.RoundId?.ToString("D"),
			["expected_state_version"] = command.ExpectedStateVersion,
			["idempotency_key"] = command.IdempotencyKey,
			["client_sequence_number"] = command.ClientSequenceNumber,
			["payload"] = NormalizePayload(command.Payload)
		};

		var json = JsonSerializer.Serialize(canonical, CabinetJsonOptions);
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
		return Convert.ToHexString(bytes);
	}

	private static IReadOnlyDictionary<string, object?> NormalizePayload(IReadOnlyDictionary<string, object?> payload)
	{
		var normalized = new SortedDictionary<string, object?>(StringComparer.Ordinal);
		foreach (var (key, value) in payload)
		{
			normalized[key] = NormalizePayloadValue(value);
		}

		return normalized;
	}

	private static object? NormalizePayloadValue(object? value)
	{
		if (value is null)
		{
			return null;
		}

		if (value is JsonElement element)
		{
			return NormalizeJsonElement(element);
		}

		if (value is decimal dec)
		{
			return dec.ToString(CultureInfo.InvariantCulture);
		}

		if (value is double dbl)
		{
			return dbl.ToString("R", CultureInfo.InvariantCulture);
		}

		if (value is float flt)
		{
			return flt.ToString("R", CultureInfo.InvariantCulture);
		}

		if (value is int or long or short or byte or bool or string or Guid)
		{
			return value is Guid guid ? guid.ToString("D") : value;
		}

		if (value is IEnumerable<int> ints)
		{
			return ints.ToArray();
		}

		if (value is IEnumerable<object?> objects && value is not string)
		{
			return objects.Select(NormalizePayloadValue).ToArray();
		}

		return value.ToString();
	}

	private static object? NormalizeJsonElement(JsonElement element)
	{
		return element.ValueKind switch
		{
			JsonValueKind.Object => element.EnumerateObject()
				.OrderBy(property => property.Name, StringComparer.Ordinal)
				.ToDictionary(property => property.Name, property => NormalizeJsonElement(property.Value), StringComparer.Ordinal),
			JsonValueKind.Array => element.EnumerateArray().Select(NormalizeJsonElement).ToArray(),
			JsonValueKind.String => element.GetString(),
			JsonValueKind.Number => element.TryGetDecimal(out var dec) ? dec.ToString(CultureInfo.InvariantCulture) : element.GetRawText(),
			JsonValueKind.True => true,
			JsonValueKind.False => false,
			JsonValueKind.Null => null,
			_ => element.GetRawText()
		};
	}

	private static decimal GetRequiredDecimalPayload(IReadOnlyDictionary<string, object?> payload, string key)
	{
		var value = GetRequiredPayloadValue(payload, key);
		return value switch
		{
			decimal dec => dec,
			int i => i,
			long l => l,
			double dbl => Convert.ToDecimal(dbl, CultureInfo.InvariantCulture),
			float flt => Convert.ToDecimal(flt, CultureInfo.InvariantCulture),
			string s when decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
			JsonElement element when element.ValueKind == JsonValueKind.Number && element.TryGetDecimal(out var parsed) => parsed,
			JsonElement element when element.ValueKind == JsonValueKind.String && decimal.TryParse(element.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) => parsed,
			_ => throw new InvalidOperationException($"Cabinet command payload '{key}' must be a decimal value.")
		};
	}

	private static int GetRequiredIntPayload(IReadOnlyDictionary<string, object?> payload, string key)
	{
		var value = GetRequiredPayloadValue(payload, key);
		return value switch
		{
			int i => i,
			long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
			decimal dec => Decimal.ToInt32(dec),
			string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
			JsonElement element when element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var parsed) => parsed,
			JsonElement element when element.ValueKind == JsonValueKind.String && int.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
			_ => throw new InvalidOperationException($"Cabinet command payload '{key}' must be an integer value.")
		};
	}

	private static Guid GetRequiredGuidPayload(IReadOnlyDictionary<string, object?> payload, string key)
	{
		var value = GetRequiredPayloadValue(payload, key);
		return value switch
		{
			Guid guid => guid,
			string s when Guid.TryParse(s, out var parsed) => parsed,
			JsonElement element when element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var parsed) => parsed,
			_ => throw new InvalidOperationException($"Cabinet command payload '{key}' must be a UUID value.")
		};
	}

	private static string GetRequiredStringPayload(IReadOnlyDictionary<string, object?> payload, string key)
	{
		var value = GetRequiredPayloadValue(payload, key);
		return value switch
		{
			string s when !string.IsNullOrWhiteSpace(s) => s,
			JsonElement element when element.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(element.GetString()) => element.GetString()!,
			_ => throw new InvalidOperationException($"Cabinet command payload '{key}' must be a non-empty string value.")
		};
	}

	private static int[] GetRequiredIntArrayPayload(IReadOnlyDictionary<string, object?> payload, string key)
	{
		var value = GetRequiredPayloadValue(payload, key);
		return value switch
		{
			int[] ints => ints,
			IEnumerable<int> ints => ints.ToArray(),
			JsonElement element when element.ValueKind == JsonValueKind.Array => element.EnumerateArray().Select(ReadJsonInt).ToArray(),
			IEnumerable<object?> objects => objects.Select(ToPayloadInt).ToArray(),
			_ => throw new InvalidOperationException($"Cabinet command payload '{key}' must be an integer array.")
		};
	}

	private static object GetRequiredPayloadValue(IReadOnlyDictionary<string, object?> payload, string key)
	{
		if (!payload.TryGetValue(key, out var value) || value is null)
		{
			throw new InvalidOperationException($"Cabinet command payload is missing required field '{key}'.");
		}

		return value;
	}

	private static int ReadJsonInt(JsonElement element)
	{
		if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var parsed))
		{
			return parsed;
		}

		throw new InvalidOperationException("Cabinet command integer array contains a non-integer value.");
	}

	private static int ToPayloadInt(object? value)
	{
		return value switch
		{
			int i => i,
			long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
			JsonElement element => ReadJsonInt(element),
			_ => throw new InvalidOperationException("Cabinet command integer array contains a non-integer value.")
		};
	}

	private static bool IsSupportedCabinetSchemaVersion(string schemaVersion)
		=> string.Equals(NormalizeCabinetSchemaVersion(schemaVersion), CabinetSchemaVersion, StringComparison.Ordinal);

	private static string NormalizeCabinetSchemaVersion(string schemaVersion)
	{
		if (string.IsNullOrWhiteSpace(schemaVersion))
		{
			return string.Empty;
		}

		return string.Equals(schemaVersion, "v1", StringComparison.OrdinalIgnoreCase)
			? CabinetSchemaVersion
			: schemaVersion.Trim().ToLowerInvariant();
	}

	private static string NormalizeCabinetCommandType(string commandType)
		=> commandType.Trim().ToLowerInvariant();

	private static bool RequiresExpectedStateVersion(string commandType)
		=> NormalizeCabinetCommandType(commandType) is not ("heartbeat" or "reconnect_sync");

	private static bool MutatesCabinetState(string commandType)
		=> NormalizeCabinetCommandType(commandType) is not ("heartbeat" or "reconnect_sync" or "bet_change");

	private static bool IsKnownCabinetCommandType(string commandType)
		=> NormalizeCabinetCommandType(commandType) is "cash_in"
			or "cash_out"
            or "reserve_stake"
            or "cancel_stake"
			or "deal"
			or "repeat_deal"
			or "draw"
			or "hold"
			or "clear_holds"
			or "double_up_start"
			or "double_up_guess"
			or "double_up_switch"
			or "swap_double_up_card"
			or "take_half"
			or "take_score"
			or "bet_change"
			or "jackpot_rank_change"
			or "reset_machine"
			or "join_machine"
			or "leave_machine"
			or "heartbeat"
			or "reconnect_sync";

	private static string BuildCabinetCommandLockKey(Guid userId, int machineId)
		=> $"{userId:N}:{machineId}";
}
