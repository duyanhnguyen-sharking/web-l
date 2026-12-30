using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Infrastructure.Exports;
using SmartCampus.Infrastructure.Notifications;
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
        else
        {
            dp.UseEphemeralDataProtectionProvider();
            services.Configure<KeyManagementOptions>(o =>
            {
                o.XmlRepository = new InMemoryDataProtectionXmlRepository();
            });
        }

        // Core pure engines
        services.AddSingleton<ITopologyAnalyzer, TopologyAnalyzer>();
        services.AddSingleton<ISnmpBandwidthCalculator, SnmpBandwidthCalculator>();
        services.AddSingleton<ITriggerEvaluator, TriggerEvaluator>();

        // Security & audit
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();
        services.AddSingleton<IApiKeyHasher, Sha256ApiKeyHasher>();
        services.AddSingleton<IAuditService, AuditService>();

        // Email & Telegram pipeline
        services.AddSingleton<IEmailQueue, EmailQueue>();
        services.AddSingleton<IEmailSender, MailKitEmailSender>();
        services.AddSingleton<TelegramAlertSender>();
        services.AddSingleton<ITelegramAlertSender>(sp => sp.GetRequiredService<TelegramAlertSender>());

        // Application asset, operations, enterprise analytics, backup & export services
        services.AddSingleton<LocationService>();
        services.AddSingleton<DeviceAssetService>();
        services.AddSingleton<TopologyService>();
        services.AddSingleton<OperationsService>();
        services.AddSingleton<NacPolicyService>();
        services.AddSingleton<DashboardQueryService>();
        services.AddSingleton<ServiceMonitorService>();
        services.AddSingleton<CampusAnalyticsService>();
        services.AddSingleton<DatabaseBackupService>();
        services.AddSingleton<ExcelExportService>();
        services.AddSingleton<PdfExportService>();

        return services;
    }

    private sealed class InMemoryDataProtectionXmlRepository : IXmlRepository
    {
        private readonly object _lock = new();
        private readonly List<XElement> _elements = [];

        public IReadOnlyCollection<XElement> GetAllElements()
        {
            lock (_lock)
                return _elements.Select(e => new XElement(e)).ToList().AsReadOnly();
        }

        public void StoreElement(XElement element, string friendlyName)
        {
            lock (_lock)
                _elements.Add(new XElement(element));
        }
    }
}
