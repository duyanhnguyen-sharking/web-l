using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using SmartCampus.Core.Interfaces;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Web.Endpoints;

public static class AccountEndpoints
{
    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/account/login-submit", async (
            HttpContext httpContext,
            [FromForm] string email,
            [FromForm] string password,
            [FromForm] string? returnUrl,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager,
            IAuditService audit) =>
        {
            var user = await userManager.FindByEmailAsync(email.Trim());
            if (user is null || !user.IsActive)
            {
                return Results.Redirect("/Account/Login?error=invalid");
            }

            var result = await signInManager.PasswordSignInAsync(user, password, isPersistent: true, lockoutOnFailure: false);
            if (!result.Succeeded)
            {
                return Results.Redirect("/Account/Login?error=invalid");
            }

            var roles = await userManager.GetRolesAsync(user);
            await audit.LogAsync(user.Email ?? user.UserName ?? "user", roles.FirstOrDefault(),
                "Login", "Auth", user.Id, "Đăng nhập hệ thống thành công",
                httpContext.Connection.RemoteIpAddress?.ToString());

            var safeReturn = !string.IsNullOrWhiteSpace(returnUrl) && Uri.IsWellFormedUriString(returnUrl, UriKind.Relative) && !returnUrl.StartsWith("//")
                ? returnUrl
                : "/";

            return Results.Redirect(safeReturn);
        }).DisableAntiforgery();

        app.MapGet("/account/logout", async (
            HttpContext httpContext,
            SignInManager<ApplicationUser> signInManager,
            IAuditService audit) =>
        {
            var name = httpContext.User.Identity?.Name ?? "unknown";
            await signInManager.SignOutAsync();
            await audit.LogAsync(name, null, "Logout", "Auth", null, "Đăng xuất khỏi hệ thống",
                httpContext.Connection.RemoteIpAddress?.ToString());
            return Results.Redirect("/Account/Login");
        });

        return app;
    }
}

