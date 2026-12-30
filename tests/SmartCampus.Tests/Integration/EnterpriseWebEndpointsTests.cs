using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartCampus.Core.Entities;
using SmartCampus.Core.Enums;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Infrastructure.Services;
using SmartCampus.Tests.Helpers;
using SmartCampus.Web.Endpoints;

namespace SmartCampus.Tests.Integration;

public class EnterpriseWebEndpointsTests
{
    private sealed class EnterpriseWebFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"Ent_{Guid.NewGuid():N}";
        private readonly string _backupDir = Path.Combine(Path.GetTempPath(), $"scm_web_bak_{Guid.NewGuid():N}");

        public string BackupDir => _backupDir;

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

                services.RemoveAll<DatabaseBackupService>();
                services.AddSingleton(sp => new DatabaseBackupService(
                    sp.GetRequiredService<IDbContextFactory<AppDbContext>>(),
                    sp.GetRequiredService<IAuditService>(),
                    sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<DatabaseBackupService>>(),
                    _backupDir));
            });
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            try { if (Directory.Exists(_backupDir)) Directory.Delete(_backupDir, recursive: true); } catch { }
        }
    }

    private static async Task SeedAsync(IServiceProvider sp)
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
    public async Task DbSeeder_SeedsPhase1To3EntitiesIdempotently()
    {
        await using var factory = new EnterpriseWebFactory();
        await SeedAsync(factory.Services);
        await SeedAsync(factory.Services);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();

        (await db.ServiceCheckTargets.CountAsync()).Should().Be(4);
        (await db.VlanSegments.CountAsync()).Should().Be(4);
        (await db.OnCallShifts.CountAsync()).Should().Be(3);
        (await db.Devices.CountAsync(d => d.VlanSegmentId != null)).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task TwoFactorAuth_FullHttpLoginAndRecoveryCodeFlow_WorksEndToEnd()
    {
        await using var factory = new EnterpriseWebFactory();
        await SeedAsync(factory.Services);

        var secret = TotpAuthenticator.GenerateBase32Secret();
        var recoveryCode = "ABCD-1234";

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var userMgr = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
            var hasher = scope.ServiceProvider.GetRequiredService<IApiKeyHasher>();

            var user = await userMgr.FindByEmailAsync("qtm@campus.local");
            user.Should().NotBeNull();
            user!.TwoFactorEnabled = true;
            user.TotpSecretEncrypted = protector.Protect(secret);
            user.RecoveryCodesHashJson = JsonSerializer.Serialize(new[] { hasher.ComputeSha256(recoveryCode) });
            await userMgr.UpdateAsync(user);
        }

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = true
        });

        // Step 1: Password login -> must NOT fully authenticate yet; must redirect to ?step=2fa with pending cookie
        var loginResp = await client.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "qtm@campus.local",
            ["password"] = "Qtm@123",
            ["returnUrl"] = "/analytics"
        }));
        loginResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        loginResp.Headers.Location!.ToString().Should().Be("/Account/Login?step=2fa");
        loginResp.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith(AccountEndpoints.Pending2FaCookieName + "=", StringComparison.Ordinal));

        // Step 2: Invalid OTP -> rejected cleanly
        var badOtp = await client.PostAsync("/account/verify-2fa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "000001"
        }));
        badOtp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        badOtp.Headers.Location!.ToString().Should().Contain("error=2fa_invalid");

        // Step 3: Valid RFC 6238 TOTP code -> full sign-in & redirect to requested returnUrl
        var validCode = TotpAuthenticator.ComputeCode(secret, DateTime.UtcNow);
        var okOtp = await client.PostAsync("/account/verify-2fa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = validCode
        }));
        okOtp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        okOtp.Headers.Location!.ToString().Should().Be("/analytics");

        // Authenticated request to SLA export succeeds!
        var slaResp = await client.GetAsync("/api/exports/sla/pdf?period=classhours&days=30");
        slaResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var pdfBytes = await slaResp.Content.ReadAsByteArrayAsync();
        Encoding.ASCII.GetString(pdfBytes, 0, 5).Should().Be("%PDF-");

        // Step 4: One-time Recovery Code flow on a fresh client
        using var client2 = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var login2 = await client2.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "qtm@campus.local",
            ["password"] = "Qtm@123"
        }));
        login2.Headers.Location!.ToString().Should().Be("/Account/Login?step=2fa");

        var recResp = await client2.PostAsync("/account/verify-2fa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = recoveryCode
        }));
        recResp.StatusCode.Should().Be(HttpStatusCode.Redirect);
        recResp.Headers.Location!.ToString().Should().Be("/");

        // Reusing the same recovery code on a third login must fail!
        using var client3 = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        await client3.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "qtm@campus.local",
            ["password"] = "Qtm@123"
        }));
        var replay = await client3.PostAsync("/account/verify-2fa", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = recoveryCode
        }));
        replay.Headers.Location!.ToString().Should().Contain("error=2fa_invalid");
    }

    [Fact]
    public async Task SlaExportsAndBackupDownloadEndpoints_EnforceAuthorizationAndReturnValidFiles()
    {
        await using var factory = new EnterpriseWebFactory();
        await SeedAsync(factory.Services);

        var backupSvc = factory.Services.GetRequiredService<DatabaseBackupService>();
        var createdBackup = await backupSvc.CreateBackupAsync("admin");

        // 1. Admin client: SLA Excel/PDF + Backup GZip download all succeed
        using var adminClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var adminLogin = await adminClient.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "admin@campus.local",
            ["password"] = "Admin@123"
        }));
        adminLogin.StatusCode.Should().Be(HttpStatusCode.Redirect);

        var slaXlsx = await adminClient.GetAsync("/api/exports/sla/excel?period=daily&days=30");
        slaXlsx.StatusCode.Should().Be(HttpStatusCode.OK);
        var xlsxBytes = await slaXlsx.Content.ReadAsByteArrayAsync();
        xlsxBytes[0].Should().Be((byte)'P');
        xlsxBytes[1].Should().Be((byte)'K');

        var bakResp = await adminClient.GetAsync($"/api/exports/backups/{Uri.EscapeDataString(createdBackup.FileName)}");
        bakResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var gzBytes = await bakResp.Content.ReadAsByteArrayAsync();
        gzBytes[0].Should().Be(0x1F);
        gzBytes[1].Should().Be(0x8B);

        // 2. Viewer (LanhDao) client: SLA export allowed, Admin backup download blocked
        using var viewerClient = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        await viewerClient.PostAsync("/account/login-submit", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = "lanhdao@campus.local",
            ["password"] = "LanhDao@123"
        }));

        var viewerSla = await viewerClient.GetAsync("/api/exports/sla/pdf?period=weekly&days=30");
        viewerSla.StatusCode.Should().Be(HttpStatusCode.OK);

        var viewerBak = await viewerClient.GetAsync($"/api/exports/backups/{Uri.EscapeDataString(createdBackup.FileName)}");
        viewerBak.StatusCode.Should().NotBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task OperationsService_CreateTicketFromAlert_AutoAssignsActiveOnCallShift()
    {
        await using var factory = new EnterpriseWebFactory();
        await SeedAsync(factory.Services);

        var dbFactory = factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var opsSvc = factory.Services.GetRequiredService<OperationsService>();

        int alertId;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var dev = await db.Devices.FirstAsync();
            var alert = new Alert
            {
                DeviceId = dev.Id,
                MetricKey = "ping_loss_percent",
                MetricValue = 100,
                Severity = AlertSeverity.Critical,
                State = AlertState.Open,
                Message = "Mất kết nối thiết bị lõi",
                FirstSeenUtc = DateTime.UtcNow,
                LastSeenUtc = DateTime.UtcNow
            };
            db.Alerts.Add(alert);
            await db.SaveChangesAsync();
            alertId = alert.Id;
        }

        var ticket = await opsSvc.CreateTicketFromAlertAsync(alertId, "qtm@campus.local", AppRoles.QTM);
        ticket.AssignedShiftId.Should().NotBeNull("phiếu sự cố tạo từ cảnh báo phải tự động gán cho ca trực đang hoạt động");
        ticket.AssignedStaffEmail.Should().NotBeNullOrWhiteSpace();
        ticket.AssignedUtc.Should().NotBeNull();
    }
}
