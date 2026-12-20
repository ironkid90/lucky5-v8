namespace Lucky5.Realtime.Services;

using Lucky5.Application.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

public sealed class CabinetOutboxPublisher(IServiceScopeFactory scopes, MachineStateNotifier notifier,
    ILogger<CabinetOutboxPublisher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IDataStore>();
            if (!store.UsesDurableSeats) return;
            try
            {
                foreach (var record in await store.GetPendingCabinetEventsAsync(50))
                {
                    await notifier.PublishCabinetEventAsync(record, stoppingToken);
                    await store.MarkCabinetEventPublishedAsync(record.EventId, DateTime.UtcNow);
                }
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(error, "Cabinet outbox publication will retry");
            }
        }
    }
}
