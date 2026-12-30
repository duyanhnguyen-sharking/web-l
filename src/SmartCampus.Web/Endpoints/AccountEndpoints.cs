using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using SmartCampus.Core.Interfaces;
using SmartCampus.Core.Security;
using SmartCampus.Infrastructure.Data;

namespace SmartCampus.Web.Endpoints;

public static class AccountEndpoints
{
    public const string LoginRateLimitPolicyName = "AccountLogin";
    public const string Pending2FaCookieName = "SmartCampus.2FA";

    private sealed record Pending2FaPayload(string UserId, DateTime ExpiresUtc, string ReturnUrl);

    public static IEndpointRouteBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/account/login-submit", async (
            HttpContext httpContext,
            [FromForm] string? email,
            [FromForm] string? password,
            [FromForm] string? returnUrl,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager,
            ISecretProtector protector,
            IAuditService audit) =>
        {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString();
            var normalizedEmail = email?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(normalizedEmail) || string.IsNullOrEmpty(password))
            {
                return Results.Redirect("/Account/Login?error=invalid");
            }

            var user = await userManager.FindByEmailAsync(normalizedEmail);
            if (user is null || !user.IsActive)
            {
                await audit.LogAsync(normalizedEmail, null, "LoginFailed", "Auth", user?.Id,
                    user is null ? "Đăng nhập thất bại: tài khoản không tồn tại" : "Đăng nhập thất bại: tài khoản đã bị khóa",
                    ip);
                return Results.Redirect("/Account/Login?error=invalid");
            }

            var check = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (check.IsLockedOut)
            {
                await audit.LogAsync(user.Email ?? normalizedEmail, null, "LoginLockedOut", "Auth", user.Id,
                    "Tài khoản bị tạm khóa do đăng nhập sai nhiều lần", ip);
                return Results.Redirect("/Account/Login?error=locked");
            }

            if (!check.Succeeded)
            {
                await audit.LogAsync(user.Email ?? normalizedEmail, null, "LoginFailed", "Auth", user.Id,
                    "Đăng nhập thất bại: sai mật khẩu", ip);
                return Results.Redirect("/Account/Login?error=invalid");
            }

            var safeReturn = IsSafeLocalUrl(returnUrl) ? returnUrl! : "/";

            // Phase 2.5: Two-Factor Authentication (RFC 6238 TOTP) challenge step
            if (user.TwoFactorEnabled && !string.IsNullOrWhiteSpace(user.TotpSecretEncrypted))
            {
                var payload = JsonSerializer.Serialize(new Pending2FaPayload(user.Id, DateTime.UtcNow.AddMinutes(5), safeReturn));
                var protectedToken = protector.Protect(payload);
                httpContext.Response.Cookies.Append(Pending2FaCookieName, protectedToken, new CookieOptions
                {
                    HttpOnly = true,
                    IsEssential = true,
                    SameSite = SameSiteMode.Lax,
                    Secure = httpContext.Request.IsHttps,
                    MaxAge = TimeSpan.FromMinutes(5)
                });

                await audit.LogAsync(user.Email ?? normalizedEmail, null, "Login2FaPending", "Auth", user.Id,
                    "Xác thực mật khẩu thành công — chờ nhập mã OTP 2FA", ip);
                return Results.Redirect("/Account/Login?step=2fa");
            }

            await signInManager.SignInAsync(user, isPersistent: true);
            var roles = await userManager.GetRolesAsync(user);
            await audit.LogAsync(user.Email ?? user.UserName ?? "user", roles.FirstOrDefault(),
                "Login", "Auth", user.Id, "Đăng nhập hệ thống thành công", ip);

            return Results.Redirect(safeReturn);
        })
        .RequireRateLimiting(LoginRateLimitPolicyName)
        .DisableAntiforgery();

        app.MapPost("/account/verify-2fa", async (
            HttpContext httpContext,
            [FromForm] string? code,
            SignInManager<ApplicationUser> signInManager,
            UserManager<ApplicationUser> userManager,
            ISecretProtector protector,
            IApiKeyHasher hasher,
            IAuditService audit) =>
        {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString();
            if (!httpContext.Request.Cookies.TryGetValue(Pending2FaCookieName, out var token) || string.IsNullOrWhiteSpace(token))
            {
                return Results.Redirect("/Account/Login?error=2fa_expired");
            }

            Pending2FaPayload? payload = null;
            try
            {
                var raw = protector.Unprotect(token);
                if (!string.IsNullOrWhiteSpace(raw))
                    payload = JsonSerializer.Deserialize<Pending2FaPayload>(raw);
            }
            catch
            {
                payload = null;
            }

            if (payload is null || payload.ExpiresUtc < DateTime.UtcNow)
            {
                httpContext.Response.Cookies.Delete(Pending2FaCookieName);
                return Results.Redirect("/Account/Login?error=2fa_expired");
            }

            var user = await userManager.FindByIdAsync(payload.UserId);
            if (user is null || !user.IsActive || !user.TwoFactorEnabled || string.IsNullOrWhiteSpace(user.TotpSecretEncrypted))
            {
                httpContext.Response.Cookies.Delete(Pending2FaCookieName);
                return Results.Redirect("/Account/Login?error=invalid");
            }

            if (await userManager.IsLockedOutAsync(user))
            {
                httpContext.Response.Cookies.Delete(Pending2FaCookieName);
                return Results.Redirect("/Account/Login?error=locked");
            }

            var secret = protector.Unprotect(user.TotpSecretEncrypted);
            var trimmedCode = code?.Trim() ?? string.Empty;
            var verified = !string.IsNullOrWhiteSpace(secret) && TotpAuthenticator.VerifyCode(secret, trimmedCode);
            var usedRecovery = false;

            if (!verified && !string.IsNullOrWhiteSpace(user.RecoveryCodesHashJson))
            {
                try
                {
                    var hashes = JsonSerializer.Deserialize<List<string>>(user.RecoveryCodesHashJson) ?? [];
                    var normalizedRecovery = trimmedCode.ToUpperInvariant();
                    var candidateHash = hasher.ComputeSha256(normalizedRecovery);
                    var idx = hashes.FindIndex(h => string.Equals(h, candidateHash, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0)
                    {
                        hashes.RemoveAt(idx);
                        user.RecoveryCodesHashJson = JsonSerializer.Serialize(hashes);
                        await userManager.UpdateAsync(user);
                        verified = true;
                        usedRecovery = true;
                    }
                }
                catch { /* ignore corrupted recovery json */ }
            }

            if (!verified)
            {
                await userManager.AccessFailedAsync(user);
                await audit.LogAsync(user.Email ?? user.UserName ?? "user", null, "Login2FaFailed", "Auth", user.Id,
                    "Sai mã xác thực 2 lớp (TOTP / Recovery Code)", ip);
                return Results.Redirect("/Account/Login?step=2fa&error=2fa_invalid");
            }

            await userManager.ResetAccessFailedCountAsync(user);
            httpContext.Response.Cookies.Delete(Pending2FaCookieName);
            await signInManager.SignInAsync(user, isPersistent: true);

            var roles = await userManager.GetRolesAsync(user);
            await audit.LogAsync(user.Email ?? user.UserName ?? "user", roles.FirstOrDefault(),
                "Login2FaVerified", "Auth", user.Id,
                usedRecovery ? "Đăng nhập thành công bằng mã khôi phục 2FA" : "Đăng nhập thành công với xác thực 2 lớp (TOTP)", ip);

            var safeReturn = IsSafeLocalUrl(payload.ReturnUrl) ? payload.ReturnUrl : "/";
            return Results.Redirect(safeReturn);
        })
        .RequireRateLimiting(LoginRateLimitPolicyName)
        .DisableAntiforgery();

        app.MapPost("/account/logout", async (
            HttpContext httpContext,
            IAntiforgery antiforgery,
            SignInManager<ApplicationUser> signInManager,
            IAuditService audit) =>
        {
            try
            {
                await antiforgery.ValidateRequestAsync(httpContext);
            }
            catch (AntiforgeryValidationException)
            {
                return Results.BadRequest(new { error = "Mã xác thực Antiforgery không hợp lệ." });
            }

            httpContext.Response.Cookies.Delete(Pending2FaCookieName);

            if (httpContext.User.Identity?.IsAuthenticated == true)
            {
                var name = httpContext.User.Identity.Name ?? "user";
                await signInManager.SignOutAsync();
                await audit.LogAsync(name, null, "Logout", "Auth", null, "Đăng xuất khỏi hệ thống",
                    httpContext.Connection.RemoteIpAddress?.ToString());
            }

            return Results.Redirect("/Account/Login");
        });

        return app;
    }

    public static bool IsSafeLocalUrl(string? url)
    {
        if (string.IsNullOrEmpty(url))
            return false;
        if (url != url.Trim())
            return false;
        if (url[0] != '/')
            return false;
        if (url.Length > 1 && (url[1] == '/' || url[1] == '\\'))
            return false;

        foreach (var ch in url)
        {
            if (char.IsControl(ch) || ch == '\\')
                return false;
        }

        return Uri.IsWellFormedUriString(url, UriKind.Relative);
    }
}
