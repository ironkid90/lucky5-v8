namespace Lucky5.Realtime;

using System.Security.Claims;
using System.Collections.Concurrent;
using System.Threading;
using Lucky5.Application.Contracts;
using Lucky5.Application.Dtos;
using Lucky5.Application.Requests;
using Lucky5.Realtime.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

// IGameService is scoped to the hub invocation; scopeFactory and hubContext are
// singletons and are the only services the disconnect grace-period timer may use
// after the hub instance is disposed.
public sealed class CarrePokerGameHub(
    IGameService gameService,
    ConnectionRegistry registry,
    ISpectatorTracker spectatorTracker,
    IServiceScopeFactory scopeFactory,
    IHubContext<CarrePokerGameHub> hubContext,
    DurableMachineSeats? durableSeats = null) : Hub
{
    // Legacy v1 events (deprecated, kept for backward compatibility during migration)
    private const string MachineStateUpdatedEvent = "MachineStateUpdated";
    private const string CardRevealedEvent = "CardRevealed";
    private const string WalletUpdatedEvent = "WalletUpdated";

    // v2 live protocol events
    private const string CardsDealtEvent = "CardsDealt";
    private const string DoubleUpWinEvent = "DoubleUpWin";
    private const string SwapDoubleUpCardEvent = "SwapDoubleUpCard";
    private const string BetPlacedEvent = "BetPlaced";
    private const string HoldCardUpdatedEvent = "HoldCardUpdated";
    private const string MachineStatusChangedEvent = "MachineStatusChanged";
    private const string UserStatusChangedEvent = "UserStatusChanged";
    private const string CabinetReplayEvent = "CabinetReplay";
    private const string CabinetSnapshotEvent = "CabinetSnapshot";
    private const string LobbyMachinesUpdatedEvent = "LobbyMachinesUpdated";
    private const string ErrorEvent = "Error";
    private const string CurrentMachineContextKey = "machine-id";

    // Seat-occupancy lock: tracks which machine is occupied by which connection
    private static readonly ConcurrentDictionary<int, string> MachineOccupancy = new();

    // Session pause grace period: when a player disconnects, their machine seat is
    // held for this duration so they can reconnect and continue where they left off.
    // This simulates the behavior of a physical arcade cabinet — if you walk away,
    // the machine doesn't instantly reset. Other players see the machine as "busy".
    private static readonly TimeSpan SessionPauseGracePeriod = TimeSpan.FromMinutes(5);

    // Pending disconnect timers: machineId → (userId, timer).
    // When a player disconnects, we start a timer. If they don't reconnect within
    // the grace period, the timer fires and releases the machine lock.
    private static readonly ConcurrentDictionary<int, (Guid UserId, Timer Timer)> PendingDisconnects = new();

    private static string SpectatorGroupName(int machineId) => $"machine:spectate:{machineId}";

    // Public group-name accessors so non-hub senders (REST controllers via
    // IMachineStateNotifier) target the exact same groups.
    public static string MachineGroupNamePublic(int machineId) => GroupName(machineId);
    public static string PlayerStateGroup(int machineId, Guid userId) => $"machine:state:{machineId}:{userId:N}";
    public static string SpectatorGroupNamePublic(int machineId) => SpectatorGroupName(machineId);

    /// <summary>Why a machine was force-released. Telemetry tag for the settlement path.</summary>
    public enum ForceReleaseReason
    {
        /// <summary>The disconnect grace-period timer expired without a reconnect.</summary>
        GraceTimeout,
        /// <summary>The heartbeat monitor pruned the occupying connection (dead client).</summary>
        HeartbeatOccupantDead,
        /// <summary>The session sweep found a stale session with residue (crash-without-disconnect).</summary>
        StaleSessionSweep
    }

    /// <summary>Outcome of <see cref="ForceReleaseMachineCoreAsync"/> — lets callers and tests
    /// assert the residue was actually cleared, not just that no exception threw.</summary>
    public sealed record ForceReleaseResult(
        bool WasOccupied,
        bool PendingEntryRemoved,
        bool Settled,
        decimal CreditsCleared,
        decimal StakeReleased);

    /// <summary>
    /// THE single settle-and-release path for an abandoned machine seat. Every watchdog
    /// (disconnect grace timer, heartbeat-pruned occupant, stale-session sweep) funnels
    /// through here so there is exactly one settlement code path and it stays idempotent
    /// by the same compare-and-remove construction the reconnect path relies on.
    ///
    /// Sequence: atomically remove the pending-disconnect entry (losing the race to a live
    /// reconnect aborts the settle), liveness-check the current occupant, release the seat,
    /// then CashOutAsync(bypassRules: true) the session — which releases any reserved stake,
    /// settles any uncompleted round, and returns remaining credits to the player's wallet —
    /// then broadcast MachineStatusChanged(isOccupied=false) + lobby update.
    ///
    /// Safe to call from any background context: touches only the hub's static state,
    /// IServiceScopeFactory and IHubContext (both singletons), never a disposed hub instance.
    /// </summary>
    /// <param name="machineId">Machine to release.</param>
    /// <param name="expectedPendingEntry">When set, the settle proceeds only if THIS exact
    /// pending-disconnect entry is still installed (the generation guard used by the grace
    /// timer: a newer entry means the seat was reclaimed or re-armed and this caller no
    /// longer owns settlement). Null = unconditional ownership (session sweep, heartbeat).</param>
    /// <param name="expectedOccupantConnectionId">When set, the settle is skipped if the
    /// seat is now held by a DIFFERENT live connection (player reconnected past the guard).</param>
    /// <param name="expectedUserId">When set, the settle targets THIS user — used by the
    /// stale-session sweep, where the session row (not the registry or pending-disconnect
    /// state) is the authoritative owner after a crash/restart. The liveness check still
    /// protects a live reconnect: if the seat is currently held by a connection the
    /// registry maps to a DIFFERENT user, the settle is skipped.</param>
    public static async Task<ForceReleaseResult> ForceReleaseMachineCoreAsync(
        int machineId,
        IServiceScopeFactory scopeFactory,
        IHubContext<CarrePokerGameHub> hubContext,
        ConnectionRegistry registry,
        ForceReleaseReason reason,
        KeyValuePair<int, (Guid UserId, Timer Timer)>? expectedPendingEntry = null,
        string? expectedOccupantConnectionId = null,
        Guid expectedUserId = default)
    {
        Guid userId = Guid.Empty;

        // Generation guard: only remove the entry this caller armed/owns. A newer
        // disconnect for the same machine installs a replacement entry — a late-firing
        // older caller must not consume it and cash out the replacement session in the
        // middle of its own grace period.
        if (expectedPendingEntry.HasValue)
        {
            if (!((ICollection<KeyValuePair<int, (Guid UserId, Timer Timer)>>)PendingDisconnects)
                    .Remove(expectedPendingEntry.Value))
            {
                // Reclaimed on reconnect, replaced by a newer disconnect, or the
                // reconnect path installed its own token — in every case this caller no
                // longer owns settlement and must not cash out.
                return new ForceReleaseResult(false, false, false, 0m, 0m);
            }
            userId = expectedPendingEntry.Value.Value.UserId;
        }
        else if (PendingDisconnects.TryRemove(machineId, out var pendingEntry))
        {
            pendingEntry.Timer.Dispose();
            userId = pendingEntry.UserId;
        }

        // Final liveness check: if the seat is now held by a live connection (player
        // reconnected but the reclaim raced past the guard), skip the settle instead of
        // yanking the credits out from under an active session. With expectedUserId set
        // (session sweep), a live occupant that resolves to the SAME user is also safe
        // to settle — that's the post-restart case where the player's own session row
        // is being swept while their new connection hasn't yet taken the seat; the
        // JoinMachine path will re-key the seat afterward. A live occupant owned by a
        // DIFFERENT user is always a hard stop.
        var wasOccupied = MachineOccupancy.TryGetValue(machineId, out var occupantAtFire);
        if (wasOccupied &&
            occupantAtFire is not null &&
            occupantAtFire != expectedOccupantConnectionId &&
            registry.TryGetUserId(occupantAtFire, out var occupantStillLive) &&
            (expectedUserId == default || occupantStillLive != expectedUserId))
        {
            return new ForceReleaseResult(true, expectedPendingEntry.HasValue || userId != Guid.Empty, false, 0m, 0m);
        }

        // If the caller didn't already establish the owner, prefer the caller-supplied
        // expectedUserId (session sweep's authoritative owner), then fall back to the
        // seat's registry mapping (heartbeat path: occupant is the dead connection).
        if (userId == Guid.Empty && expectedUserId != default)
        {
            userId = expectedUserId;
        }
        if (userId == Guid.Empty && wasOccupied && occupantAtFire is not null)
        {
            registry.TryGetUserId(occupantAtFire, out userId);
        }

        MachineOccupancy.TryRemove(machineId, out _);

        // Settle: return remaining machine credits to the player's wallet. CashOutCoreAsync
        // releases any reserved stake first, resolves any uncompleted round via the core
        // draw path, finalizes pending DU winnings, and zeroes the session — the full
        // residue clear, through the existing money path.
        decimal creditsCleared = 0m;
        var settled = false;
        if (userId != Guid.Empty)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var scopedStore = scope.ServiceProvider.GetRequiredService<Lucky5.Application.Interfaces.IDataStore>();
                var preSession = await scopedStore.GetMachineSessionAsync(userId, machineId);
                var scopedGameService = scope.ServiceProvider.GetRequiredService<IGameService>();
                await scopedGameService.CashOutAsync(userId, machineId, CancellationToken.None, bypassRules: true);
                creditsCleared = preSession?.MachineCredits ?? 0m;
                settled = true;
            }
            catch (Exception ex)
            {
                // Log but don't throw — we still need to release the machine.
                Console.WriteLine($"[ForceRelease:{reason}] CashOut failed for user {userId} on machine {machineId}: {ex}");
            }
        }

        _ = hubContext.Clients.All.SendAsync(MachineStatusChangedEvent,
            new { machineId, isOccupied = false, playerId = (int?)null, gameId = 0 },
            CancellationToken.None);
        if (userId != Guid.Empty)
        {
            _ = hubContext.Clients.All.SendAsync(UserStatusChangedEvent,
                new { userId = GetMemberId(userId), state = "Idle" },
                CancellationToken.None);
        }
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var scopedGameService = scope.ServiceProvider.GetRequiredService<IGameService>();
            await BroadcastLobbyMachinesUpdatedCoreAsync(scopedGameService, registry, hubContext.Clients.All, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[ForceRelease:{reason}] Lobby broadcast failed for machine {machineId}: {ex.Message}");
        }

        return new ForceReleaseResult(wasOccupied, true, settled, creditsCleared, 0m);
    }

    /// <summary>
    /// Heartbeat signal hook: the heartbeat monitor pruned this connection as stale.
    /// If the connection currently holds a machine seat, route the seat through the
    /// standard grace-period path — the seat is NOT killed instantly (a flaky heartbeat
    /// must not instantly end a session; the 5-min grace is the product contract), but
    /// it must not stay locked forever either (previously the occupancy entry survived
    /// the registry prune with no timer ever armed).
    /// Returns true if a grace countdown was (or already is) armed for a machine.
    /// </summary>
    public static bool HandleStaleConnection(
        string connectionId,
        IServiceScopeFactory scopeFactory,
        IHubContext<CarrePokerGameHub> hubContext,
        ConnectionRegistry registry)
    {
        var armed = false;
        foreach (var kvp in MachineOccupancy)
        {
            if (kvp.Value != connectionId)
            {
                continue;
            }

            var machineId = kvp.Key;
            if (PendingDisconnects.TryGetValue(machineId, out var existingPending))
            {
                // A grace/settlement entry already exists. If it belongs to a DIFFERENT
                // user than the stale connection's owner, the seat has changed hands
                // without clearing the lock — settle immediately rather than leaving
                // the stale connection's occupancy entry to rot under the new owner.
                if (registry.TryGetUserId(connectionId, out var staleOwnerId)
                    && staleOwnerId != Guid.Empty
                    && existingPending.UserId != staleOwnerId)
                {
                    _ = ForceReleaseMachineCoreAsync(
                        machineId, scopeFactory, hubContext, registry,
                        ForceReleaseReason.HeartbeatOccupantDead,
                        expectedOccupantConnectionId: connectionId);
                    armed = true;
                }
                // Same-user pending entry: the existing timer owns settlement.
                continue;
            }

            if (!registry.TryGetUserId(connectionId, out var userId) || userId == Guid.Empty)
            {
                // Registry already pruned it and no user attached: release immediately
                // through the core path (no grace owner to protect).
                _ = ForceReleaseMachineCoreAsync(
                    machineId, scopeFactory, hubContext, registry,
                    ForceReleaseReason.HeartbeatOccupantDead,
                    expectedOccupantConnectionId: connectionId);
                armed = true;
                continue;
            }

            // Arm a real grace countdown exactly as OnDisconnectedAsync would have, with
            // the pruned connection recorded as the expected occupant.
            Timer? timer = null;
            timer = new Timer(async _timerState =>
            {
                var myEntry = new KeyValuePair<int, (Guid UserId, Timer Timer)>(machineId, (userId, timer!));
                await ForceReleaseMachineCoreAsync(
                    machineId, scopeFactory, hubContext, registry,
                    ForceReleaseReason.HeartbeatOccupantDead,
                    expectedPendingEntry: myEntry,
                    expectedOccupantConnectionId: connectionId);
            }, null, SessionPauseGracePeriod, Timeout.InfiniteTimeSpan);

            PendingDisconnects[machineId] = (userId, timer);
            armed = true;
        }
        return armed;
    }

    public override Task OnConnectedAsync()
    {
        if (TryGetUserId(out var userId))
        {
            registry.Add(Context.ConnectionId, userId);
            // Emit UserStatusChanged for lobby presence
            _ = Clients.All.SendAsync(UserStatusChangedEvent, new { userId = GetMemberId(userId), state = "Active" }, Context.ConnectionAborted);
        }

        return base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (durableSeats is { Enabled: true })
        {
            registry.Remove(Context.ConnectionId);
            await RemoveDisconnectedSpectatorAsync();
            await base.OnDisconnectedAsync(exception);
            return;
        }

        if (TryGetUserId(out var userId))
        {
            registry.Remove(Context.ConnectionId);
            // Emit UserStatusChanged for lobby presence — "Reconnecting" state
            _ = Clients.All.SendAsync(UserStatusChangedEvent, new { userId = GetMemberId(userId), state = "Reconnecting" }, Context.ConnectionAborted);
        }

        if (TryGetCurrentMachineId(out var machineId))
        {
            // Race guard: the player may have ALREADY reconnected on a new
            // connection and reclaimed the seat before this disconnect callback
            // ran (server-side disconnect detection via keep-alive timeout is
            // slower than the client's automatic reconnect). If a live
            // connection of the same user now holds the seat, do not arm the
            // auto-cashout timer — the session is continuing just fine.
            var seatReclaimedBySameUser =
                MachineOccupancy.TryGetValue(machineId, out var currentOccupant) &&
                currentOccupant != Context.ConnectionId &&
                registry.TryGetUserId(currentOccupant, out var occupantUserId) &&
                TryGetUserId(out var disconnectedUserId) &&
                occupantUserId == disconnectedUserId;

            if (!seatReclaimedBySameUser)
            {
            // Capture everything the timer needs NOW. Hub Context/Clients and the
            // scoped gameService are disposed when this callback returns, so the
            // timer may only use captured locals and singleton services
            // (scopeFactory, hubContext, registry).
            var disconnectedConnectionId = Context.ConnectionId;

            // ReconnectSync leaves a dormant settlement-token entry installed for
            // the live connection. On disconnect we adopt it: index-assignment
            // replaces the token with our real grace countdown in one atomic write
            // (no remove-then-add window for a stale timer to slip through).
            Timer? oldEntryTimer = PendingDisconnects.TryGetValue(machineId, out var existingEntry)
                ? existingEntry.Timer
                : null;

            // Don't immediately release the machine lock. Instead, start a grace-period
            // timer. If the same player reconnects within the window, they resume their
            // session (DU, win settlement, etc.). If the timer expires, the machine
            // is released and the player's credits are auto-cashed out to their wallet.
            Timer? timer = null;
            timer = new Timer(async _timerState =>
            {
                // Generation guard: only the entry THIS timer armed owns settlement.
                // The core path re-checks it atomically and aborts if the seat was
                // reclaimed or re-armed — a late-firing older timer must not cash out
                // the replacement session in the middle of its own grace period.
                var myEntry = new KeyValuePair<int, (Guid UserId, Timer Timer)>(machineId, (userId, timer!));
                await ForceReleaseMachineCoreAsync(
                    machineId,
                    scopeFactory,
                    hubContext,
                    registry,
                    ForceReleaseReason.GraceTimeout,
                    expectedPendingEntry: myEntry,
                    expectedOccupantConnectionId: disconnectedConnectionId);
            }, null, SessionPauseGracePeriod, Timeout.InfiniteTimeSpan);

            PendingDisconnects[machineId] = (userId, timer);

            // Dispose the dormant settlement-token timer installed by ReconnectSync
            // (or an older pending entry) — the real grace countdown now owns it.
            oldEntryTimer?.Dispose();

            // Machine still appears occupied to other players during the grace period.
            // The lobby shows "Reconnecting" state.
            }
        }

        await RemoveDisconnectedSpectatorAsync();
        Context.Items.Remove(CurrentMachineContextKey);
        await base.OnDisconnectedAsync(exception);
    }

    private async Task RemoveDisconnectedSpectatorAsync()
    {
        if (Context.Items.TryGetValue("spectate-machine-id", out var specObj) && specObj is int specMachineId)
        {
            spectatorTracker.RemoveSpectator(specMachineId, Context.ConnectionId);
            var count = spectatorTracker.GetSpectatorCount(specMachineId);
            await Clients.All.SendAsync("SpectatorsChanged", new { machineId = specMachineId, count }, CancellationToken.None);
            await BroadcastLobbyMachinesUpdatedAsync(CancellationToken.None);
        }
    }

    internal static bool HasLiveSeat(int machineId, ConnectionRegistry connections)
        => MachineOccupancy.TryGetValue(machineId, out var connection) && connections.TryGetUserId(connection, out _);

    public async Task JoinMachine(int machineId)
    {
        if (machineId <= 0)
        {
            await EmitErrorAsync("INVALID_MACHINE", "Machine id must be positive.");
            throw new HubException("Machine id must be positive.");
        }

        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }
        if (durableSeats is { Enabled: true })
        {
            if (!await durableSeats.ClaimAsync(machineId, userId, Context.ConnectionId, Context.ConnectionAborted))
                throw new HubException("Machine is unavailable or occupied");
            if (TryGetCurrentMachineId(out var previous) && previous != machineId)
                await LeaveMachine(previous);
            Context.Items[CurrentMachineContextKey] = machineId;
            await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(machineId));
            await Groups.AddToGroupAsync(Context.ConnectionId, PlayerStateGroup(machineId, userId));
            await BroadcastMachineStateAsync(machineId, Clients.Caller, Context.ConnectionAborted, userId);
            await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);
            return;
        }
        var hasUserId = true;
        var isReclaimingPendingSeat = false;

        // If this machine has a pending disconnect for the SAME user, cancel
        // the timer — the player is back. A different user's pending entry is
        // never touched: it protects the original owner's grace window.
        // The compare-and-remove (KeyValuePair) overload is atomic: no interleaved
        // disconnect can slip a different entry between the check and the removal.
        if (hasUserId &&
            PendingDisconnects.TryGetValue(machineId, out var pending) &&
            pending.UserId == userId &&
            ((ICollection<KeyValuePair<int, (Guid UserId, Timer Timer)>>)PendingDisconnects)
                .Remove(new KeyValuePair<int, (Guid UserId, Timer Timer)>(machineId, pending)))
        {
            pending.Timer.Dispose();
            isReclaimingPendingSeat = true;
        }

        // Seat-occupancy lock: check if machine is already occupied
        if (MachineOccupancy.TryGetValue(machineId, out var occupyingConnectionId) &&
            occupyingConnectionId != Context.ConnectionId)
        {
            // A pending grace entry owned by someone else means the original
            // owner's session is still protected — block regardless of whether
            // the old occupant connection is already gone from the registry.
            var anotherUserHasPendingGrace =
                PendingDisconnects.TryGetValue(machineId, out var graceEntry) &&
                (!hasUserId || graceEntry.UserId != userId);

            var occupantIsStaleSameUser =
                hasUserId &&
                !anotherUserHasPendingGrace &&
                (!registry.TryGetUserId(occupyingConnectionId, out var occupyingUserId)
                    || occupyingUserId == userId);

            if (isReclaimingPendingSeat || occupantIsStaleSameUser)
            {
                // Our own pending seat, a dead occupant connection, or another
                // connection of the SAME user (join-as-reconnect fallback). A live
                // seat owned by a different user is never stolen here.
                MachineOccupancy[machineId] = Context.ConnectionId;
            }
            else
            {
                await EmitErrorAsync("MACHINE_OCCUPIED", "Machine is already occupied by another player.");
                throw new HubException("Machine is already occupied by another player.");
            }
        }
        else
        {
            // Acquire lock on new machine when not currently occupied.
            MachineOccupancy[machineId] = Context.ConnectionId;
        }

        // Install the same settlement token ReconnectSync leaves behind (see
        // ReconnectSync for the contract): a dormant pending-disconnect entry that
        // makes an in-flight grace timer abort, and that OnDisconnectedAsync adopts
        // and converts into the real grace countdown on the next disconnect.
        // Only install when no pending entry exists, or when the existing entry is
        // OURS (refresh). Never overwrite another user's pending grace entry —
        // that entry is what protects the original owner's reconnect window.
        if (hasUserId)
        {
            var reclaimTimer = new Timer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            if (PendingDisconnects.TryGetValue(machineId, out var previousEntry) && previousEntry.UserId == userId)
            {
                // Refresh our own stale token — its dormant timer is dead weight now.
                previousEntry.Timer.Dispose();
                PendingDisconnects[machineId] = (userId, reclaimTimer);
            }
            else if (!PendingDisconnects.ContainsKey(machineId))
            {
                PendingDisconnects[machineId] = (userId, reclaimTimer);
            }
            else
            {
                // Another user's pending grace entry — leave it untouched.
                reclaimTimer.Dispose();
            }
        }

        // Release previous machine lock if switching machines
        if (TryGetCurrentMachineId(out var previousMachineId) && previousMachineId != machineId)
        {
            MachineOccupancy.TryRemove(previousMachineId, out _);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(previousMachineId));
        }

        Context.Items[CurrentMachineContextKey] = machineId;
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(machineId));
            await Groups.AddToGroupAsync(Context.ConnectionId, PlayerStateGroup(machineId, userId));

        // Emit MachineStatusChanged for lobby presence
        if (hasUserId)
        {
            await Clients.All.SendAsync(MachineStatusChangedEvent,
                new { machineId, isOccupied = true, playerId = GetMemberId(userId), gameId = 0 },
                Context.ConnectionAborted);
            await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);
        }

        await BroadcastMachineStateAsync(machineId, Clients.Caller, Context.ConnectionAborted, userId);
    }

    public async Task LeaveMachine(int machineId)
    {
        if (machineId <= 0)
        {
            return;
        }

        if (durableSeats is { Enabled: true })
        {
            if (TryGetUserId(out var owner))
            {
                await durableSeats.ReleaseAsync(machineId, owner, Context.ConnectionId, expiredOnly: false, Context.ConnectionAborted);
                await Groups.RemoveFromGroupAsync(Context.ConnectionId, PlayerStateGroup(machineId, owner));
            }
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(machineId));
            if (TryGetCurrentMachineId(out var current) && current == machineId)
                Context.Items.Remove(CurrentMachineContextKey);
            await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);
            return;
        }

        // Release seat-occupancy lock and any settlement token this connection
        // holds — a clean leave is not a disconnect, so no grace-period reclaim
        // (or worse, a stale-timer cashout) may follow.
        MachineOccupancy.TryRemove(machineId, out _);
        if (PendingDisconnects.TryRemove(machineId, out var leftPending))
        {
            leftPending.Timer.Dispose();
        }

        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(machineId));

        if (TryGetUserId(out var userId))
        {
            try
            {
                await gameService.CashOutAsync(userId, machineId, Context.ConnectionAborted, bypassRules: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LeaveMachine] Auto-cashout error for user {userId} on machine {machineId}: {ex.Message}");
            }
        }

        // Emit MachineStatusChanged for lobby presence
        await Clients.All.SendAsync(MachineStatusChangedEvent,
            new { machineId, isOccupied = false, playerId = (int?)null, gameId = 0 },
            Context.ConnectionAborted);
        await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);

        if (TryGetCurrentMachineId(out var currentMachineId) && currentMachineId == machineId)
        {
            Context.Items.Remove(CurrentMachineContextKey);
        }
    }

    public async Task JoinMachineAsSpectator(int machineId)
    {
        if (machineId <= 0) return;

        spectatorTracker.AddSpectator(machineId, Context.ConnectionId);

        Context.Items["spectate-machine-id"] = machineId;
        await Groups.AddToGroupAsync(Context.ConnectionId, SpectatorGroupName(machineId));
        
        var count = spectatorTracker.GetSpectatorCount(machineId);
        await Clients.All.SendAsync("SpectatorsChanged", new { machineId, count }, Context.ConnectionAborted);
        await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);
        await BroadcastMachineStateAsync(machineId, Clients.Caller, Context.ConnectionAborted);
    }

    public async Task LeaveMachineAsSpectator(int machineId)
    {
        if (machineId <= 0) return;

        spectatorTracker.RemoveSpectator(machineId, Context.ConnectionId);

        Context.Items.Remove("spectate-machine-id");
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, SpectatorGroupName(machineId));

        var count = spectatorTracker.GetSpectatorCount(machineId);
        await Clients.All.SendAsync("SpectatorsChanged", new { machineId, count }, Context.ConnectionAborted);
        await BroadcastLobbyMachinesUpdatedAsync(Context.ConnectionAborted);
    }

    public async Task Deal(int machineId, decimal betAmount)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        if (machineId <= 0)
        {
            await EmitErrorAsync("INVALID_MACHINE", "Machine id must be positive.");
            throw new HubException("Machine id must be positive.");
        }

        if (betAmount <= 0)
        {
            await EmitErrorAsync("INVALID_BET", "Bet amount must be positive.");
            throw new HubException("Bet amount must be positive.");
        }

        Context.Items[CurrentMachineContextKey] = machineId;

        // Emit BetPlaced for presentation sync
        var cursor = await gameService.GetCabinetStateCursorAsync(userId, machineId, Context.ConnectionAborted);
        await Clients.Groups(GroupName(machineId), SpectatorGroupName(machineId)).SendAsync(BetPlacedEvent,
            new { machineId, memberId = GetMemberId(userId), stake = betAmount, stateVersion = cursor.StateVersion, sequenceNumber = cursor.SequenceNumber },
            Context.ConnectionAborted);

        var result = await gameService.DealAsync(
            userId,
            new DealRequest(machineId, betAmount),
            Context.ConnectionAborted);

        await Clients.Caller.SendAsync(CardsDealtEvent, result, Context.ConnectionAborted);
        await BroadcastMachineStateAsync(machineId, Clients.Groups(GroupName(machineId), SpectatorGroupName(machineId)), Context.ConnectionAborted, userId);
    }

    public async Task Draw(Guid roundId, int[] holdIndexes)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var normalizedHoldIndexes = (holdIndexes ?? [])
            .Where(index => index >= 0 && index < 5)
            .Distinct()
            .OrderBy(index => index)
            .ToArray();

        // Emit HoldCardUpdated for presentation sync
        if (TryGetCurrentMachineId(out var machineId))
        {
            var holds = new bool[5];
            foreach (var index in normalizedHoldIndexes)
            {
                if (index >= 0 && index < 5)
                {
                    holds[index] = true;
                }
            }
            var cursor = await gameService.GetCabinetStateCursorAsync(userId, machineId, Context.ConnectionAborted);
            await Clients.Groups(GroupName(machineId), SpectatorGroupName(machineId)).SendAsync(HoldCardUpdatedEvent,
                new { machineId, memberId = GetMemberId(userId), holds, stateVersion = cursor.StateVersion, sequenceNumber = cursor.SequenceNumber },
                Context.ConnectionAborted);
        }

        var result = await gameService.DrawAsync(
            userId,
            new DrawRequest(roundId, normalizedHoldIndexes),
            Context.ConnectionAborted);

        await Clients.Caller.SendAsync(CardRevealedEvent, result, Context.ConnectionAborted);
        await Clients.Caller.SendAsync(
            WalletUpdatedEvent,
            new
            {
                result.RoundId,
                result.WalletBalanceAfterRound
            },
            Context.ConnectionAborted);

        if (TryGetCurrentMachineId(out machineId))
        {
            await BroadcastMachineStateAsync(machineId, Clients.Groups(GroupName(machineId), SpectatorGroupName(machineId)), Context.ConnectionAborted, userId);
        }
    }

    public async Task DoubleUp(Guid roundId, string guess)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var result = await gameService.GuessDoubleUpAsync(userId, roundId, guess, Context.ConnectionAborted);
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        var cursor = duMachineId > 0
            ? await gameService.GetCabinetStateCursorAsync(userId, duMachineId, Context.ConnectionAborted)
            : (StateVersion: 0L, SequenceNumber: 0L);
        // Emit DoubleUpWin (v2) instead of RewardStatus (v1)
        await Clients.Caller.SendAsync(DoubleUpWinEvent, result with { StateVersion = cursor.StateVersion, SequenceNumber = cursor.SequenceNumber }, Context.ConnectionAborted);
        await Clients.Caller.SendAsync("DoubleUpCard", new { roundId, guess }, Context.ConnectionAborted);

        // Broadcast machine state to group and spectators so all watchers see the DU result
        if (duMachineId > 0)
        {
            await BroadcastMachineStateAsync(duMachineId, Clients.Groups(GroupName(duMachineId), SpectatorGroupName(duMachineId)), Context.ConnectionAborted, userId);
        }
    }

    public async Task StartDoubleUp(Guid roundId)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var result = await gameService.StartDoubleUpAsync(userId, roundId, Context.ConnectionAborted);
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        var cursor = duMachineId > 0
            ? await gameService.GetCabinetStateCursorAsync(userId, duMachineId, Context.ConnectionAborted)
            : (StateVersion: 0L, SequenceNumber: 0L);
        await Clients.Caller.SendAsync(DoubleUpWinEvent, result with { StateVersion = cursor.StateVersion, SequenceNumber = cursor.SequenceNumber }, Context.ConnectionAborted);

        // Broadcast machine state to group and spectators
        if (duMachineId > 0)
        {
            await BroadcastMachineStateAsync(duMachineId, Clients.Groups(GroupName(duMachineId), SpectatorGroupName(duMachineId)), Context.ConnectionAborted, userId);
        }
    }

    public async Task SwitchDoubleUpDealer(Guid roundId)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var result = await gameService.SwitchDealerAsync(userId, roundId, Context.ConnectionAborted);
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        var cursor = duMachineId > 0
            ? await gameService.GetCabinetStateCursorAsync(userId, duMachineId, Context.ConnectionAborted)
            : (StateVersion: 0L, SequenceNumber: 0L);
        await Clients.Caller.SendAsync(DoubleUpWinEvent, result with { StateVersion = cursor.StateVersion, SequenceNumber = cursor.SequenceNumber }, Context.ConnectionAborted);

        // Broadcast machine state to group and spectators
        if (duMachineId > 0)
        {
            await BroadcastMachineStateAsync(duMachineId, Clients.Groups(GroupName(duMachineId), SpectatorGroupName(duMachineId)), Context.ConnectionAborted, userId);
        }
    }

    public async Task SwapDoubleUpCard(Guid roundId, int swapPosition)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var result = await gameService.SwapDoubleUpCardAsync(userId, roundId, swapPosition, Context.ConnectionAborted);
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        var cursor = duMachineId > 0
            ? await gameService.GetCabinetStateCursorAsync(userId, duMachineId, Context.ConnectionAborted)
            : (StateVersion: 0L, SequenceNumber: 0L);
        await Clients.Caller.SendAsync(SwapDoubleUpCardEvent, result with { StateVersion = cursor.StateVersion, SequenceNumber = cursor.SequenceNumber }, Context.ConnectionAborted);
    }

    public async Task CashoutDoubleUp(Guid roundId)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        var result = await gameService.CashoutDoubleUpAsync(userId, roundId, Context.ConnectionAborted);
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        var cursor = duMachineId > 0
            ? await gameService.GetCabinetStateCursorAsync(userId, duMachineId, Context.ConnectionAborted)
            : (StateVersion: 0L, SequenceNumber: 0L);
        await Clients.Caller.SendAsync(DoubleUpWinEvent, result with { StateVersion = cursor.StateVersion, SequenceNumber = cursor.SequenceNumber }, Context.ConnectionAborted);

        // Broadcast machine state to group and spectators — cashout changes credits
        if (duMachineId > 0)
        {
            await BroadcastMachineStateAsync(duMachineId, Clients.Groups(GroupName(duMachineId), SpectatorGroupName(duMachineId)), Context.ConnectionAborted, userId);
        }
    }

    public Task TakeHalfDoubleUp(Guid roundId) => TakeHalfDoubleUpCore(roundId, 0);

    public Task TakeHalfDoubleUpAtStep(Guid roundId, int expectedRoundIndex)
        => TakeHalfDoubleUpCore(roundId, expectedRoundIndex);

    private async Task TakeHalfDoubleUpCore(Guid roundId, int expectedRoundIndex)
    {
        if (!TryGetUserId(out var userId))
        {
            await EmitErrorAsync("UNAUTHORIZED", "Unauthorized");
            throw new HubException("Unauthorized");
        }

        if (expectedRoundIndex < 0)
            throw new HubException("Invalid double-up step");

        DoubleUpResultDto result;
        try
        {
            result = await gameService.TakeHalfAsync(userId, roundId, Context.ConnectionAborted, expectedRoundIndex);
        }
        catch (InvalidOperationException error)
        {
            throw new HubException(error.Message);
        }
        var duMachineId = TryGetCurrentMachineId(out var mId) ? mId : 0;
        await Clients.Caller.SendAsync(DoubleUpWinEvent, result, Context.ConnectionAborted);

        // Broadcast machine state to group and spectators — take-half changes credits
        if (duMachineId > 0)
        {
            await BroadcastMachineStateAsync(duMachineId, Clients.Groups(GroupName(duMachineId), SpectatorGroupName(duMachineId)), Context.ConnectionAborted, userId);
        }
    }

    public async Task Heartbeat()
    {
        registry.Touch(Context.ConnectionId);
        if (durableSeats is { Enabled: true } && TryGetCurrentMachineId(out var machineId) && TryGetUserId(out var owner))
            await durableSeats.TouchAsync(machineId, owner, Context.ConnectionId, Context.ConnectionAborted);
    }

    public async Task GetAvailableMachines(int gameId)
    {
        var machines = await gameService.GetMachinesAsync(Context.ConnectionAborted);
        await Clients.Caller.SendAsync("AvailableMachines", machines, Context.ConnectionAborted);
    }

    public async Task GetLobbySnapshot(CancellationToken cancellationToken = default)
    {
        await BroadcastLobbyMachinesUpdatedAsync(cancellationToken);
    }

    public async Task ReconnectSync(int machineId, long lastStateVersion = 0, long lastSequenceNumber = 0)
    {
        if (durableSeats is { Enabled: true })
        {
            await JoinMachine(machineId);
            if (TryGetUserId(out var owner))
            {
                var replay = await gameService.GetCabinetReplayAsync(owner, machineId, lastStateVersion, lastSequenceNumber, Context.ConnectionAborted);
                await Clients.Caller.SendAsync(CabinetReplayEvent, replay, Context.ConnectionAborted);
            }
            return;
        }

        Context.Items[CurrentMachineContextKey] = machineId;
        registry.Touch(Context.ConnectionId);

        if (TryGetUserId(out var userId))
        {
            // The player is back — cancel the pending-disconnect auto-cashout
            // timer. Without this, a player who recovers via ReconnectSync (the
            // primary client reconnect path) still gets cashed out and loses
            // their seat when the grace-period timer fires mid-session.
            var reclaimedPendingSeat = false;
            if (PendingDisconnects.TryGetValue(machineId, out var pending) &&
                pending.UserId == userId &&
                ((ICollection<KeyValuePair<int, (Guid UserId, Timer Timer)>>)PendingDisconnects)
                    .Remove(new KeyValuePair<int, (Guid UserId, Timer Timer)>(machineId, pending)))
            {
                pending.Timer.Dispose();
                reclaimedPendingSeat = true;
            }

            // Reclaim the seat for this connection. SignalR reconnects with a NEW
            // connection id and group memberships do not survive reconnects, so
            // both the occupancy map and the group must be refreshed — otherwise
            // the seat points at a dead connection (machine looks occupied forever,
            // or freed by the timer while the player is still playing).
            var seatReclaimed = false;
            if (MachineOccupancy.TryGetValue(machineId, out var occupyingConnectionId))
            {
                if (occupyingConnectionId == Context.ConnectionId)
                {
                    seatReclaimed = true;
                }
                else
                {
                    // A pending grace entry owned by a DIFFERENT user protects the
                    // original owner's session — never steal the seat or replace
                    // their settlement token, even if the old occupant connection
                    // is already gone from the registry.
                    var anotherUserHasPendingGrace =
                        PendingDisconnects.TryGetValue(machineId, out var graceEntry) &&
                        graceEntry.UserId != userId;

                    if (!anotherUserHasPendingGrace &&
                        (reclaimedPendingSeat
                            || !registry.TryGetUserId(occupyingConnectionId, out var occupyingUserId)
                            || occupyingUserId == userId))
                    {
                        // Our own pending seat, a dead occupant connection, or another
                        // connection of the SAME user (covers the race where this
                        // reconnect is processed before the old connection's
                        // OnDisconnectedAsync). A live seat owned by a different user
                        // is never stolen here.
                        MachineOccupancy[machineId] = Context.ConnectionId;
                        seatReclaimed = true;
                    }
                }
            }
            else
            {
                MachineOccupancy[machineId] = Context.ConnectionId;
                seatReclaimed = true;
            }

            if (seatReclaimed)
            {
                // Settlement token: install a fresh pending-disconnect entry for this
                // connection and leave it installed for the life of the connection.
                // It serves two purposes:
                //  1. Mutual exclusion with an in-flight grace-period timer — the
                //     timer compares against the entry it armed, sees this replacement
                //     entry, and aborts instead of cashing out under the reclaimed seat.
                //  2. Instant recovery if this connection drops — its
                //     OnDisconnectedAsync adopts the entry by replacing the timer with
                //     a real grace-period countdown (no scan-remove-add race).
                var reclaimTimer = new Timer(static _ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                if (PendingDisconnects.TryGetValue(machineId, out var previousEntry) && previousEntry.UserId == userId)
                {
                    previousEntry.Timer.Dispose();
                    PendingDisconnects[machineId] = (userId, reclaimTimer);
                }
                else if (!PendingDisconnects.ContainsKey(machineId))
                {
                    PendingDisconnects[machineId] = (userId, reclaimTimer);
                }
                else
                {
                    // Another user's pending grace entry — never overwrite it.
                    reclaimTimer.Dispose();
                }

                await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(machineId));
            await Groups.AddToGroupAsync(Context.ConnectionId, PlayerStateGroup(machineId, userId));
            }

            var replay = await gameService.GetCabinetReplayAsync(userId, machineId, lastStateVersion, lastSequenceNumber, Context.ConnectionAborted);
            await Clients.Caller.SendAsync(CabinetReplayEvent, replay, Context.ConnectionAborted);
            if (replay.Snapshot is not null)
            {
                await Clients.Caller.SendAsync(CabinetSnapshotEvent, replay.Snapshot, Context.ConnectionAborted);
            }

            await BroadcastMachineStateAsync(machineId, Clients.Caller, Context.ConnectionAborted, userId);
        }
        else
        {
            await BroadcastMachineStateAsync(machineId, Clients.Caller, Context.ConnectionAborted);
        }
    }

    private async Task BroadcastMachineStateAsync(int machineId, IClientProxy target, CancellationToken cancellationToken, Guid? userId = null)
    {
        var state = await gameService.GetMachineStateAsync(machineId, cancellationToken, userId);
        await target.SendAsync(MachineStateUpdatedEvent, state, cancellationToken);
    }

    private Task BroadcastLobbyMachinesUpdatedAsync(CancellationToken cancellationToken)
        => BroadcastLobbyMachinesUpdatedCoreAsync(gameService, registry, Clients.All, cancellationToken);

    // Static core so post-disposal callers (the grace-period timer, which cannot
    // touch hub Clients or the hub-scoped gameService) can broadcast through
    // IHubContext with a freshly scoped game service.
    private static async Task BroadcastLobbyMachinesUpdatedCoreAsync(
        IGameService scopedGameService,
        ConnectionRegistry connectionRegistry,
        IClientProxy target,
        CancellationToken cancellationToken)
    {
        var lobbyMachines = await scopedGameService.GetLobbyMachinesAsync(Guid.Empty, cancellationToken);

        var result = new List<LobbyMachineInfo>();
        foreach (var machine in lobbyMachines)
        {
            // Lobby is occupancy-only by design (Ai9 Finding 2 class): no occupant
            // identity — neither the real username nor the GetMemberId pseudo-id —
            // leaves the server on the floor list. "Who is at which machine" is
            // revealed only to joined spectators of that machine, never on the lobby.
            var isOccupied = machine.IsOccupied || MachineOccupancy.ContainsKey(machine.Id);
            result.Add(new LobbyMachineInfo(machine.Id, isOccupied, machine.SpectatorCount, machine.IdleSecondsRemaining, machine.ReservedUntilUtc));
        }

        await target.SendAsync(LobbyMachinesUpdatedEvent, result, cancellationToken);
    }

    private Task EmitErrorAsync(string code, string message)
        => Clients.Caller.SendAsync(ErrorEvent, new { code, message }, Context.ConnectionAborted);

    private bool TryGetCurrentMachineId(out int machineId)
    {
        machineId = 0;

        if (!Context.Items.TryGetValue(CurrentMachineContextKey, out var value) || value is null)
        {
            return false;
        }

        return value switch
        {
            int intValue => (machineId = intValue) > 0,
            long longValue => (machineId = checked((int)longValue)) > 0,
            string stringValue when int.TryParse(stringValue, out var parsed) => (machineId = parsed) > 0,
            _ => false
        };
    }

    private bool TryGetUserId(out Guid userId)
    {
        userId = Guid.Empty;
        var value = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        return value is not null && Guid.TryParse(value, out userId);
    }

    private static int GetMemberId(Guid userId)
    {
        // TODO: In production, this should map Guid to the actual integer memberId from the database
        // For now, use a simple hash to generate a stable integer
        return Math.Abs(userId.GetHashCode() % 1000000);
    }

    private static string GroupName(int machineId) => $"machine:{machineId}";
}
