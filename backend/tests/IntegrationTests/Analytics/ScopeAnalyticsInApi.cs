using Microsoft.Extensions.DependencyInjection;
using Aictiq.Modules.Analytics;
using Aictiq.Modules.WorkItems.Contracts;
using Aictiq.SharedKernel.Events;

namespace Aictiq.IntegrationTests.Analytics;

/// <summary>
/// The analytics scope handler is registered only in the Workers host. A test that drains the
/// outbox through the API host's services adds it here, so the scope events land in analytics
/// as Workers would put them. Integration events are never dispatched in-process, so the outbox
/// processor stays its only caller.
/// </summary>
internal static class ScopeAnalyticsInApi
{
    public static IServiceCollection AddScopeAnalyticsHandler(this IServiceCollection services)
    {
        var handlerType = typeof(AnalyticsDbContext).Assembly.GetType("Aictiq.Modules.Analytics.Events.ScopeAnalyticsEventHandler", throwOnError: true)!;
        services.AddScoped(typeof(IDomainEventHandler<SprintScopeChanged>), handlerType);
        return services;
    }
}
