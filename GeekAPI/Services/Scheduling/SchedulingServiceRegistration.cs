using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Scheduling;

public static class SchedulingServiceRegistration
{
    /// <summary>
    /// GeekAPI's one <see cref="Scheduler"/>, a hosted service, for every <see cref="IScheduledWork"/> registered; and the stop GeekAPI
    /// takes when GeekRepository answers a load or a claim with an error (<see cref="StopGeekApi"/>). A client registers its works as
    /// <see cref="IScheduledWork"/> singletons.
    /// </summary>
    public static IServiceCollection AddScheduler(this IServiceCollection services, Func<IServiceProvider, SchedulerSettings> settings)
    {
        services.TryAddSingleton<IStopGeekApi, StopGeekApi>();
        services.AddSingleton(settings);
        services.AddSingleton<Scheduler>();
        services.AddSingleton<IScheduler>(sp => sp.GetRequiredService<Scheduler>());
        services.AddHostedService(sp => sp.GetRequiredService<Scheduler>());
        return services;
    }
}
