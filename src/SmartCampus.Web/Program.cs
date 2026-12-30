using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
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
    options.Lockout.AllowedForNewUsers = true;
    options.Lockout.MaxFailedAccessAttempts = 5;
    options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(10);
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();

builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromSeconds(15);
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.AccessDeniedPath = "/Account/AccessDenied";
    options.ExpireTimeSpan = TimeSpan.FromHours(12);
    options.SlidingExpiration = true;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

    var defaultValidate = options.Events.OnValidatePrincipal;
    options.Events.OnValidatePrincipal = async context =>
    {
        if (defaultValidate is not null)
            await defaultValidate(context);

        if (context.Principal?.Identity?.IsAuthenticated != true)
            return;

        var userManager = context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
        var user = await userManager.GetUserAsync(context.Principal);
        if (user is null || !user.IsActive)
        {
            context.RejectPrincipal();
            await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
    };
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AppPolicies.Viewer, p => p.RequireRole(AppRoles.Admin, AppRoles.QTM, AppRoles.LanhDao));
    options.AddPolicy(AppPolicies.Operator, p => p.RequireRole(AppRoles.Admin, AppRoles.QTM));
    options.AddPolicy(AppPolicies.Administrator, p => p.RequireRole(AppRoles.Admin));
});

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();

// Rate Limiting: O(1) bounded buckets for Agent API + strict IP limiters for Enroll & Login
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // IP-level guard for /api/agent/* prevents random X-Api-Key bypass from a single IP
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
    {
        if (!httpContext.Request.Path.StartsWithSegments("/api/agent", StringComparison.OrdinalIgnoreCase))
            return RateLimitPartition.GetNoLimiter("non-agent");

        var cfg = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseLimit = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:PermitLimit") ?? 60, 1, 100_000);
        var ipGuardLimit = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:IpGuardPermitLimit") ?? Math.Max(baseLimit * 5, 120), 1, 500_000);
        var windowSec = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:WindowSeconds") ?? 60, 1, 3600);
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";

        return RateLimitPartition.GetFixedWindowLimiter($"agent-ip:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = ipGuardLimit,
            Window = TimeSpan.FromSeconds(windowSec),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    // O(1) bounded 4096-bucket limiter for API-key authenticated Agent endpoints
    options.AddPolicy(AgentEndpoints.RateLimitPolicyName, httpContext =>
    {
        var cfg = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var permitLimit = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:PermitLimit") ?? 60, 1, 100_000);
        var windowSec = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:WindowSeconds") ?? 60, 1, 3600);
        var rawKey = httpContext.Request.Headers["X-Api-Key"].FirstOrDefault();

        string partitionKey;
        if (!string.IsNullOrWhiteSpace(rawKey))
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey.Trim()));
            var bucket = BinaryPrimitives.ReadUInt32LittleEndian(hash) % 4096u;
            partitionKey = $"kb:{bucket}";
        }
        else
        {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";
            partitionKey = $"nokey:{ip}";
        }

        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSec),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    // Strict IP-based limiter for /api/agent/enroll (no X-Api-Key)
    options.AddPolicy(AgentEndpoints.EnrollRateLimitPolicyName, httpContext =>
    {
        var cfg = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var permitLimit = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:EnrollPermitLimit") ?? 15, 1, 10_000);
        var windowSec = Math.Clamp(cfg.GetValue<int?>("AgentRateLimit:WindowSeconds") ?? 60, 1, 3600);
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";

        return RateLimitPartition.GetFixedWindowLimiter($"enroll-ip:{ip}", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitLimit,
            Window = TimeSpan.FromSeconds(windowSec),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    });

    // Strict IP-based brute-force limiter for /account/login-submit
    options.AddPolicy(AccountEndpoints.LoginRateLimitPolicyName, httpContext =>
    {
        var cfg = httpContext.RequestServices.GetRequiredService<IConfiguration>();
        var permitLimit = Math.Clamp(cfg.GetValue<int?>("LoginRateLimit:PermitLimit") ?? 20, 1, 10_000);
        var windowSec = Math.Clamp(cfg.GetValue<int?>("LoginRateLimit:WindowSeconds") ?? 60, 1, 3600);
        var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "anonymous";

        return RateLimitPartition.GetFixedWindowLimiter($"login-ip:{ip}", _ => new FixedWindowRateLimiterOptions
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
