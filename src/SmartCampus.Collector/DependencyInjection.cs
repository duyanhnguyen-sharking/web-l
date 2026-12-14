using Microsoft.Extensions.DependencyInjection;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Interfaces;

namespace SmartCampus.Collector;

public static class DependencyInjection
{
    public static IServiceCollection AddSmartCampusCollectors(
        this IServiceCollection services,
        bool registerBackgroundServices = true)
    {
        services.AddSingleton<IMonitoringEventBus, MonitoringEventBus>();
        services.AddSingleton<ISimulationController, SimulationControlService>();
        services.AddSingleton<AlertEvaluationService>();
        services.AddSingleton<IAlertEvaluationProcessor>(sp => sp.GetRequiredService<AlertEvaluationService>());
        services.AddSingleton<IDiscoveryRunner, DiscoveryService>();
        services.AddSingleton<RetentionJob>();
        services.AddSingleton<IRetentionRunner>(sp => sp.GetRequiredService<RetentionJob>());

        if (registerBackgroundServices)
        {
            services.AddHostedService<PingCollectorService>();
            services.AddHostedService<SnmpCollectorService>();
            services.AddHostedService<SimulationCollectorService>();
            services.AddHostedService<EmailDispatcherService>();
            services.AddHostedService(sp => sp.GetRequiredService<RetentionJob>());
        }

        return services;
    }
}

