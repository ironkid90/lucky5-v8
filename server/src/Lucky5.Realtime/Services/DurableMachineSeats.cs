namespace Lucky5.Realtime.Services;

using Lucky5.Application.Contracts;
using Lucky5.Application.Interfaces;
using Lucky5.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public sealed class DurableMachineSeats(IDataStore store, IGameService game)
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    public bool Enabled => store.UsesDurableSeats;

    public Task<bool> ClaimAsync(int machineId, Guid user, string connection, CancellationToken ct)
        => store.ExecuteAtomicallyAsync(async () =>
        {
            var machine = await store.GetMachineAsync(machineId);
            if (machine is not { IsOpen: true }) return false;
            var seat = await store.GetSeatAsync(machineId);
            var expires = DateTime.UtcNow + Grace;
            if (seat is null)
            {
                await store.AddSeatAsync(new MachineSeatLease
                    { MachineId = machineId, UserId = user, ConnectionId = connection, ExpiresUtc = expires });
                return true;
            }
            if (seat.UserId != user || seat.ExpiresUtc <= DateTime.UtcNow) return false;
            seat.ConnectionId = connection;
            seat.ExpiresUtc = expires;
            await store.UpdateSeatAsync(seat);
            return true;
        }, ct);

    public Task<bool> TouchAsync(int machineId, Guid user, string connection, CancellationToken ct)
        => store.ExecuteAtomicallyAsync(async () =>
        {
            var seat = await store.GetSeatAsync(machineId);
            if (seat is null || seat.UserId != user || seat.ConnectionId != connection || seat.ExpiresUtc <= DateTime.UtcNow)
                return false;
            seat.ExpiresUtc = DateTime.UtcNow + Grace;
            await store.UpdateSeatAsync(seat);
            return true;
        }, ct);

    public Task<bool> ReleaseAsync(int machineId, Guid user, string connection, bool expiredOnly, CancellationToken ct)
        => store.ExecuteAtomicallyAsync(async () =>
        {
            var seat = await store.GetSeatAsync(machineId);
            if (seat is null || seat.UserId != user || seat.ConnectionId != connection
                || (expiredOnly && seat.ExpiresUtc > DateTime.UtcNow))
                return false;
            // A seat that was claimed but never funded might not have a session row.
            if (await store.GetMachineSessionAsync(user, machineId) is not null)
                await game.CashOutAsync(user, machineId, ct, bypassRules: true);
            await store.RemoveSeatAsync(seat);
            return true;
        }, ct);

    public Task<IReadOnlyList<MachineSeatLease>> ExpiredAsync() => store.ListExpiredSeatsAsync(DateTime.UtcNow);
}

public sealed class DurableMachineSeatSweep(IServiceScopeFactory scopes, ILogger<DurableMachineSeatSweep> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var readScope = scopes.CreateAsyncScope();
                var reader = readScope.ServiceProvider.GetRequiredService<DurableMachineSeats>();
                if (!reader.Enabled) return;
                foreach (var seat in await reader.ExpiredAsync())
                {
                    try
                    {
                        await using var writeScope = scopes.CreateAsyncScope();
                        var writer = writeScope.ServiceProvider.GetRequiredService<DurableMachineSeats>();
                        await writer.ReleaseAsync(seat.MachineId, seat.UserId, seat.ConnectionId, expiredOnly: true, stoppingToken);
                    }
                    catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogWarning(error, "Settlement of expired seat {MachineId} will retry", seat.MachineId);
                    }
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Could not read expired seats");
            }
        }
    }
}
