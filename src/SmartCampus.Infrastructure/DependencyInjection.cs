using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Infrastructure.Exports;
using SmartCampus.Infrastructure.Security;
using SmartCampus.Infrastructure.Services;

namespace SmartCampus.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddSmartCampusInfrastructure(
        this IServiceCollection services,
        string connectionString,
        bool persistDataProtectionToDb = true)
    {
        services.AddDbContextFactory<AppDbContext>(opt => opt.UseSqlServer(connectionString));
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext());

        var dp = services.AddDataProtection().SetApplicationName("SmartCampusMonitor");
        if (persistDataProtectionToDb)
        {
            dp.PersistKeysToDbContext<AppDbContext>();
        }

        // Core pure engines
        services.AddSingleton<ITopologyAnalyzer, TopologyAnalyzer>();
        services.AddSingleton<ISnmpBandwidthCalculator, SnmpBandwidthCalculator>();
        services.AddSingleton<ITriggerEvaluator, TriggerEvaluator>();

        // Security & audit
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<IApiKeyHasher, Sha256ApiKeyHasher>();
        services.AddSingleton<IAuditService, AuditService>();

        // Email pipeline
        services.AddSingleton<IEmailQueue, EmailQueue>();
        services.AddSingleton<IEmailSender, MailKitEmailSender>();

        // Application asset, operations & export services
        services.AddSingleton<LocationService>();
        services.AddSingleton<DeviceAssetService>();
        services.AddSingleton<TopologyService>();
        services.AddSingleton<OperationsService>();
        services.AddSingleton<DashboardQueryService>();
        services.AddSingleton<ExcelExportService>();
        services.AddSingleton<PdfExportService>();

        return services;
    }
}
