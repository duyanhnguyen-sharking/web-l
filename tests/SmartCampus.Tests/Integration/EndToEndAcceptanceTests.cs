using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
using SmartCampus.Web.Endpoints;

namespace SmartCampus.Tests.Integration;

public class EndToEndAcceptanceTests
{
    private sealed class E2EWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"E2E_{Guid.NewGuid():N}";
        private readonly string? _templatePath;

        public E2EWebFactory(string? templatePath = null) => _templatePath = templatePath;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            if (!string.IsNullOrWhiteSpace(_templatePath))
            {
                builder.ConfigureAppConfiguration((_, cfg) =>
                {
                    cfg.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["AgentDeployment:TemplatePath"] = _templatePath
                    });
                });
            }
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

    [Fact]
    public async Task AuthHardening_OpenRedirectBlocked_LogoutRequiresPostWithAntiforgery_DeactivatedSessionRevoked_AndExportErrorsReturn404And400()
    {
        // 1. Open Redirect guard
        AccountEndpoints.IsSafeLocalUrl("/").Should().BeTrue();
        AccountEndpoints.IsSafeLocalUrl("/devices/1?tab=metrics").Should().BeTrue();
        AccountEndpoints.IsSafeLocalUrl("/\\evil.com").Should().BeFalse();
        AccountEndpoints.IsSafeLocalUrl(" //evil.com").Should().BeFalse();
        AccountEndpoints.IsSafeLocalUrl("//evil.com").Should().BeFalse();
        AccountEndpoints.IsSafeLocalUrl("https://evil.com").Should().BeFalse();
        AccountEndpoints.IsSafeLocalUrl("/ok\r\nSet-Cookie: a=b").Should().BeFalse();

        await using var factory = new E2EWebFactory();
        await SeedFullDatabaseAsync(factory.Services);

        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

        // 2. GET /account/logout is rejected (405) & POST without antiforgery returns 400
        var getLogout = await client.GetAsync("/account/logout");
        getLogout.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);

        var postLogoutNoToken = await client.PostAsync("/account/logout", new FormUrlEncodedContent(new Dictionary<string, string>()));
        postLogoutNoToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 3. Login as QTM with malicious returnUrl -> redirected safely to "/"
        var loginResp = await client.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "qtm@campus.local",
            ["password"] = "Qtm@123",
            ["returnUrl"] = "/\\evil.com"
        }));
        loginResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        loginResp.Headers.Location!.ToString().Should().Be("/");

        // 4. GET /api/agent/installer/device/1 is rejected (405) & POST without antiforgery returns 400
        var getInstaller = await client.GetAsync("/api/agent/installer/device/1");
        getInstaller.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);

        var postInstallerNoToken = await client.PostAsync("/api/agent/installer/device/1", new FormUrlEncodedContent(new Dictionary<string, string>()));
        postInstallerNoToken.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 5. Export edge cases: nonexistent device -> 404, invalid format -> 400
        var missingProfile = await client.GetAsync("/api/exports/device-profile/99999/pdf");
        missingProfile.StatusCode.Should().Be(HttpStatusCode.NotFound);

        var invalidFormat = await client.GetAsync("/api/exports/devices/csv");
        invalidFormat.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 6. Deactivating user immediately revokes existing session cookie on next request
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var qtmUser = await userMgr.FindByEmailAsync("qtm@campus.local");
            qtmUser!.IsActive = false;
            await userMgr.UpdateAsync(qtmUser);
            await userMgr.UpdateSecurityStampAsync(qtmUser);
        }

        var afterLockExport = await client.GetAsync("/api/exports/devices/excel");
        afterLockExport.StatusCode.Should().Be(HttpStatusCode.Redirect);
        afterLockExport.Headers.Location!.ToString().Should().Contain("/Account/Login");

        // 7. Account lockout after 5 failed attempts on lanhdao@campus.local
        var bruteClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        HttpResponseMessage? lastLogin = null;
        for (int i = 0; i < 5; i++)
        {
            lastLogin = await bruteClient.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["email"] = "lanhdao@campus.local",
                ["password"] = "WrongPass@999"
            }));
        }
        lastLogin!.StatusCode.Should().Be(HttpStatusCode.Redirect);
        lastLogin.Headers.Location!.ToString().Should().Contain("error=locked");
    }

    [Fact]
    public async Task AntiforgeryPositiveFlow_HomeIssuesCookie_DeviceInstallerAndLogoutPostSucceedWithValidToken()
    {
        var tempTemplate = Path.Combine(Path.GetTempPath(), $"scm-e2e-installer-{Guid.NewGuid():N}.exe");
        var basePayload = new byte[8192];
        RandomNumberGenerator.Fill(basePayload);
        await File.WriteAllBytesAsync(tempTemplate, basePayload);

        try
        {
            await using var factory = new E2EWebFactory(tempTemplate);
            await SeedFullDatabaseAsync(factory.Services);

            var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            int serverId;
            await using (var db = await dbFactory.CreateDbContextAsync())
            {
                serverId = (await db.Devices.SingleAsync(d => d.AssetCode == "SRV-A1-01")).Id;
            }

            var client = factory.CreateClient(new WebApplicationFactoryClientOptions
            {
                AllowAutoRedirect = false,
                HandleCookies = true
            });

            // 1. Login as Operator (QTM)
            var login = await client.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["email"] = "qtm@campus.local",
                ["password"] = "Qtm@123"
            }));
            login.StatusCode.Should().Be(HttpStatusCode.Redirect);

            // 2. GET / (InteractiveServerRenderMode prerender:false) MUST emit both Antiforgery cookie and csrf-token
            var homeResp = await client.GetAsync("/");
            homeResp.StatusCode.Should().Be(HttpStatusCode.OK);
            homeResp.Headers.TryGetValues("Set-Cookie", out var homeCookies).Should().BeTrue();
            homeCookies!.Should().Contain(c => c.Contains(".AspNetCore.Antiforgery.", StringComparison.Ordinal));

            var homeHtml = await homeResp.Content.ReadAsStringAsync();
            var match = Regex.Match(homeHtml, "name=\"csrf-token\"\\s+content=\"([^\"]+)\"");
            match.Success.Should().BeTrue("GET / must expose non-empty csrf-token even with prerender:false");
            var requestToken = WebUtility.HtmlDecode(match.Groups[1].Value);

            // 4. Positive POST /api/agent/installer/device/{id} with valid Antiforgery token -> 200 .exe with embedded config
            var installerResp = await client.PostAsync($"/api/agent/installer/device/{serverId}", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = requestToken,
                ["serverUrl"] = "http://10.10.1.10:5080",
                ["intervalSeconds"] = "15",
                ["services"] = "MSSQLSERVER,Spooler"
            }));
            installerResp.StatusCode.Should().Be(HttpStatusCode.OK);
            installerResp.Content.Headers.ContentType!.MediaType.Should().Be("application/octet-stream");
            var exeBytes = await installerResp.Content.ReadAsByteArrayAsync();
            exeBytes.Length.Should().BeGreaterThan(basePayload.Length);
            using (var ms = new MemoryStream(exeBytes))
            {
                var embedded = AgentConfigTrailer.TryReadFromStream(ms);
                embedded.Should().NotBeNull();
                embedded!.ServerUrl.Should().Be("http://10.10.1.10:5080");
                embedded.ApiKey.Should().StartWith("scm_");
                embedded.IntervalSeconds.Should().Be(15);
            }

            // 5. Positive POST /account/logout with valid Antiforgery token -> 302 /Account/Login and session cleared
            var logoutResp = await client.PostAsync("/account/logout", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = requestToken
            }));
            logoutResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
            logoutResp.Headers.Location!.ToString().Should().Be("/Account/Login");

            var afterLogout = await client.GetAsync("/api/exports/devices/excel");
            afterLogout.StatusCode.Should().Be(HttpStatusCode.Redirect);
            afterLogout.Headers.Location!.ToString().Should().Contain("/Account/Login");
        }
        finally
        {
            if (File.Exists(tempTemplate)) File.Delete(tempTemplate);
        }
    }
}

