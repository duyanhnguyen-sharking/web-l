using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;
using QuestPDF.Infrastructure;
using SmartCampus.Collector;
using SmartCampus.Core.Engines;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure;
using SmartCampus.Infrastructure.Data;
using SmartCampus.Web.Components;
using SmartCampus.Web.Endpoints;
using SmartCampus.Web.Services;
using SmartCampus.Web.Theme;

QuestPDF.Settings.License = LicenseType.Community;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseWindowsService(options => options.ServiceName = "SmartCampusMonitorWeb");

var isTesting = builder.Environment.IsEnvironment("Testing");
var connStr = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Server=.;Database=SmartCampusMonitor;Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

builder.Services.AddSmartCampusInfrastructure(connStr, persistDataProtectionToDb: !isTesting);
builder.Services.AddSmartCampusCollectors(registerBackgroundServices: !isTesting);

// Identity + Cookie Auth + RBAC
builder.Services.AddIdentity<ApplicationUser, IdentityRole>(options =>
{
    options.Password.RequireDigit = true;
    options.Password.RequiredLength = 6;
    options.Password.RequireNonAlphanumeric = false;
    options.Password.RequireUppercase = true;
    options.Password.RequireLowercase = true;
    options.User.RequireUniqueEmail = true;
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AppPolicies.Viewer, p => p.RequireRole(AppRoles.Admin, AppRoles.QTM, AppRoles.LanhDao));
    options.AddPolicy(AppPolicies.Operator, p => p.RequireRole(AppRoles.Admin, AppRoles.QTM));
    options.AddPolicy(AppPolicies.Administrator, p => p.RequireRole(AppRoles.Admin));
});

builder.Services.AddCascadingAuthenticationState();

// Rate Limiting for Agent Intake API
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(AgentEndpoints.RateLimitPolicyName, httpContext =>
    {
        var cfg = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var permitLimit = cfg.GetValue<int?>("AgentRateLimit:PermitLimit") ?? 60;
        var windowSec = cfg.GetValue<int?>("AgentRateLimit:WindowSeconds") ?? 60;
        var key = httpContext.Request.Headers["X-Api-Key"].FirstOrDefault()
                  ?? httpContext.Connection.RemoteIpAddress?.ToString()
                  ?? "anonymous";
        return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSec),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });
});

// Blazor Interactive Server + MudBlazor
builder.Services.AddHttpClient("AdGuardSync", client =>
{
    client.Timeout = TimeSpan.FromSeconds(8);
});
builder.Services.AddSingleton<LocalWebActivityCollector>();
builder.Services.AddSingleton<AgentPackageService>();
builder.Services.AddSingleton<LanMonitorService>();
builder.Services.AddSingleton<ModemSnmpService>();
builder.Services.AddSingleton<WebActivityService>();
builder.Services.AddSingleton<ISnmpExternalTargetsProvider>(sp => sp.GetRequiredService<ModemSnmpService>());
if (!isTesting)
{
    builder.Services.AddHostedService<LanMonitorHostedService>();
    builder.Services.AddHostedService<ModemSnmpHostedService>();
    builder.Services.AddHostedService<DnsForwarderHostedService>();
}
builder.Services.AddMudServices();
builder.Services.AddScoped<UiThemeState>();
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

// Ensure database is migrated and seeded on startup (non-Testing)
if (!isTesting)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();

    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
    var hasher = scope.ServiceProvider.GetRequiredService<IApiKeyHasher>();
    var protector = scope.ServiceProvider.GetRequiredService<ISecretProtector>();
    await DbSeeder.SeedAsync(db, userManager, roleManager, hasher, protector);
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapAccountEndpoints();
app.MapAgentEndpoints();
app.MapExportEndpoints();

app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program { }
