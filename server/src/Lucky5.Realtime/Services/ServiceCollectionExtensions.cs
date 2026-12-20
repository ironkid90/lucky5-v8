namespace Lucky5.Realtime.Services;

using Microsoft.Extensions.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddLucky5Realtime(this IServiceCollection services)
    {
        services.AddSingleton<ConnectionRegistry>();
        services.AddSingleton<MachineStateNotifier>();
        services.AddSingleton<Lucky5.Application.Contracts.IMachineStateNotifier>(sp => sp.GetRequiredService<MachineStateNotifier>());
        services.AddHostedService<CabinetOutboxPublisher>();
        services.AddScoped<DurableMachineSeats>();
        services.AddHostedService<DurableMachineSeatSweep>();
        services.AddHostedService<HeartbeatMonitorService>();
        services.AddHostedService<SessionCleanupService>();
        return services;
    }
}
