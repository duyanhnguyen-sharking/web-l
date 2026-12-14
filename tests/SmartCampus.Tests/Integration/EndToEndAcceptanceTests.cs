using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using SmartCampus.Collector.EventBus;
using SmartCampus.Collector.Services;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Email;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;

namespace SmartCampus.Tests.Integration;

public class EndToEndAcceptanceTests
{
    private sealed class E2EWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"E2E_{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IDbContextFactory<AppDbContext>>();
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                var memFactory = new InMemoryDbContextFactory(_dbName);
                services.AddSingleton<IDbContextFactory<AppDbContext>>(memFactory);
                services.AddScoped(_ => memFactory.CreateDbContext());
            });
        }
    }

    private static async Task SeedFullDatabaseAsync(IServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleMgr = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var hasher = scope.ServiceProvider.GetRequiredService<IApiKeyHasher>();
        var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
        await DbSeeder.SeedAsync(db, userMgr, roleMgr, hasher, protector);
    }

    [Fact]
    public async Task DbSeeder_IsIdempotent_Creates12Devices3Users3RolesWithoutDuplicates()
    {
        await using var factory = new E2EWebFactory();
        await SeedFullDatabaseAsync(factory.Services);
        await SeedFullDatabaseAsync(factory.Services); // Run twice!

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();

        (await db.Devices.CountAsync()).Should().Be(12);
        (await db.TopologyLinks.CountAsync()).Should().Be(11);
        (await db.MonitoringTemplates.CountAsync()).Should().Be(3);
        (await db.Users.CountAsync()).Should().Be(3);
        (await db.Roles.CountAsync()).Should().Be(3);
    }

    [Fact]
    public async Task SimulationLabOutage_CoreSwitchDown_SuppressesSubtree_CreatesBm04_AndRecoversCleanly()
    {
        await using var factory = new E2EWebFactory();
        await SeedFullDatabaseAsync(factory.Services);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var simController = factory.Services.GetRequiredService<ISimulationController>();
        var topologyAnalyzer = factory.Services.GetRequiredService<ITopologyAnalyzer>();
        var alertProcessor = factory.Services.GetRequiredService<IAlertEvaluationProcessor>();
        var eventBus = factory.Services.GetRequiredService<IMonitoringEventBus>();
        var opsSvc = factory.Services.GetRequiredService<OperationsService>();

        var simCollector = new SimulationCollectorService(
            dbFactory, simController, topologyAnalyzer, alertProcessor, eventBus,
            NullLogger<SimulationCollectorService>.Instance);

        int coreSwitchId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var core = await db.Devices.SingleAsync(d => d.AssetCode == "SW-A1-01");
            coreSwitchId = core.Id;
        }

        // Inject outage on Core Switch and run 3 simulation ticks (anti-flapping threshold = 3)
        await simController.InjectDeviceOutageAsync(coreSwitchId, true);
        for (int i = 0; i < 3; i++)
        {
            await simCollector.RunSimulationTickAsync();
        }

        int coreAlertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var core = await db.Devices.SingleAsync(d => d.Id == coreSwitchId);
            core.OperationalStatus.Should().Be(OperationalStatus.Critical);
            core.IsSuppressed.Should().BeFalse();

            var labSwitch = await db.Devices.SingleAsync(d => d.AssetCode == "SW-A201-01");
            labSwitch.IsSuppressed.Should().BeTrue();

            var alerts = await db.Alerts.Where(a => a.State != AlertState.Resolved).ToListAsync();
            var coreAlert = alerts.Single(a => a.DeviceId == coreSwitchId && a.State == AlertState.Open);
            coreAlert.AffectedCount.Should().BeGreaterThanOrEqualTo(6);
            coreAlertId = coreAlert.Id;

            alerts.Where(a => a.DeviceId != coreSwitchId).Should().OnlyContain(a => a.State == AlertState.Suppressed);
        }

        // 1-click create Incident Ticket BM/04 from Root Cause Alert
        var ticket = await opsSvc.CreateTicketFromAlertAsync(coreAlertId, "qtm@campus.local", "QTM");
        ticket.DeviceId.Should().Be(coreSwitchId);
        ticket.RootCauseAnalysis.Should().Contain("SW-A201-01");

        // Recover outage (2 healthy ticks)
        await simController.ResetAllFaultsAsync();
        for (int i = 0; i < 2; i++)
        {
            await simCollector.RunSimulationTickAsync();
        }

        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var core = await db.Devices.SingleAsync(d => d.Id == coreSwitchId);
            core.OperationalStatus.Should().Be(OperationalStatus.Online);
            core.IsSuppressed.Should().BeFalse();

            var openOutages = await db.Alerts.Where(a => a.State != AlertState.Resolved && a.MetricKey == "ping_loss_percent").ToListAsync();
            openOutages.Should().BeEmpty();
        }
    }

    [Fact]
    public async Task RbacAndExports_UnauthenticatedRedirected_LanhDaoDownloadsExports_AdminAccessesSettings()
    {
        await using var factory = new E2EWebFactory();
        await SeedFullDatabaseAsync(factory.Services);

        var anonClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var unauthExport = await anonClient.GetAsync("/api/exports/bm01/pdf");
        unauthExport.StatusCode.Should().Be(HttpStatusCode.Redirect);
        unauthExport.Headers.Location!.ToString().Should().Contain("/Account/Login");

        // Login as LanhDao (Read-only viewer role)
        var viewerClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true, HandleCookies = true });
        var loginLanhDao = await viewerClient.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "lanhdao@campus.local",
            ["password"] = "LanhDao@123"
        }));
        loginLanhDao.StatusCode.Should().Be(HttpStatusCode.OK);

        // LanhDao CAN download BM/01..04 Excel & PDF
        var bm01Pdf = await viewerClient.GetAsync("/api/exports/bm01/pdf");
        bm01Pdf.StatusCode.Should().Be(HttpStatusCode.OK);
        var pdfBytes = await bm01Pdf.Content.ReadAsByteArrayAsync();
        Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");

        var bm04Excel = await viewerClient.GetAsync("/api/exports/bm04/excel");
        bm04Excel.StatusCode.Should().Be(HttpStatusCode.OK);

        // LanhDao CANNOT access /settings (Admin only) -> Access Denied
        var settingsForViewer = await viewerClient.GetAsync("/settings");
        var settingsBody = await settingsForViewer.Content.ReadAsStringAsync();
        settingsBody.Should().Contain("Không có quyền truy cập");

        // Login as Admin -> CAN access /settings
        var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = true, HandleCookies = true });
        await adminClient.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "admin@campus.local",
            ["password"] = "Admin@123"
        }));
        var settingsForAdmin = await adminClient.GetAsync("/settings");
        settingsForAdmin.StatusCode.Should().Be(HttpStatusCode.OK);
        (await settingsForAdmin.Content.ReadAsStringAsync()).Should().NotContain("Không có quyền truy cập");
    }
}

