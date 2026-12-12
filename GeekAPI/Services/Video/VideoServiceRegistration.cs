using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Video;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Video;

public static class VideoServiceRegistration
{
    /// <summary>
    /// Registers Geek-Video's GeekRepository HTTP client, storyboard copy guardrail validator,
    /// single-use SignalR live tickets, and workspace/worker live event broadcaster.
    /// </summary>
    public static IServiceCollection AddVideoServices(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped(sp => new HttpVideoRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpVideoRepository>>()));
        services.AddScoped<IVideoRepositoryClient>(sp => sp.GetRequiredService<HttpVideoRepository>());

        services.AddScoped<VideoGuardrailValidator>();
        services.AddSingleton<VideoLiveTickets>();
        services.AddSingleton<VideoLiveEvents>();
        return services;
    }
}
