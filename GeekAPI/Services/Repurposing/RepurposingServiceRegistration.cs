using GeekAPI.HttpClients;
using GeekAPI.Services.Repurposing.Agents;
using GeekApplication.Interfaces.Repurposing;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace GeekAPI.Services.Repurposing;

public static class RepurposingServiceRegistration
{
    /// <summary>
    /// Geek-Social-v2's GeekAPI side: its store over repo/repurposing/* (one <see cref="HttpRepurposingRepository"/> per request,
    /// serving all five store interfaces), the RAG-owner gate (read once here, so a malformed owner stops the start), the worker's
    /// wake queue, the hub notifier, the run starter, and the agents, their judge and the worker that runs them.
    /// </summary>
    public static IServiceCollection AddRepurposing(this IServiceCollection services) =>
        services.AddRepurposing(Environment.GetEnvironmentVariable);

    internal static IServiceCollection AddRepurposing(this IServiceCollection services, Func<string, string?> readEnvironment)
    {
        services.AddScoped(sp => new HttpRepurposingRepository(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("GeekRepository"),
            sp.GetRequiredService<ILogger<HttpRepurposingRepository>>()));
        services.AddScoped<IRepurposingTenantStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IRepurposeWorkflowStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IWorkflowStepLogStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IRepurposingCtaStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());
        services.AddScoped<IHeldPostStore>(sp => sp.GetRequiredService<HttpRepurposingRepository>());

        services.AddSingleton(RepurposingRagAccess.From(readEnvironment));
        services.AddSingleton<RepurposeWorkQueue>();
        services.AddSingleton<IRepurposeProgressNotifier, RepurposeProgressNotifier>();
        services.AddScoped<RepurposeWorkflowStarter>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(RepurposingAgentSettings.From(readEnvironment));
        services.AddScoped<RepurposeAgentRunner>();

        // The agents' judge and the carousel measure it shares with the carousel agent, the orchestrator, and the durable worker.
        services.AddSingleton<ICarouselFitter, CarouselDeckFitter>();
        services.AddSingleton<ChannelQaJudge>();
        services.AddScoped<RepurposeOrchestrator>();
        services.AddSingleton(RepurposeWorkerSettings.From(readEnvironment));
        services.AddSingleton<RepurposeLeaseTimers>();
        services.AddScoped<RepurposeWorkflowProcessor>();
        services.AddHostedService<RepurposeOrchestratorWorker>();
        return services;
    }
}
