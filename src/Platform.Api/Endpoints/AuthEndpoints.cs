using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Platform.Application;

namespace Platform.Api.Endpoints;

public sealed record LoginRequest(string Email, string Password, string? TotpCode);
public sealed record CodeRequest(string Code);
public sealed record PasswordRequest(string Password);
public sealed record ChangePasswordRequest(string Current, string Next);

internal static class AuthEndpoints
{
    public static void MapAuth(this RouteGroupBuilder api)
    {
        var auth = api.MapGroup("/auth");

        auth.MapPost("/login", async (LoginRequest r, AuthService s, HttpContext http) =>
        {
            var user = await s.LoginAsync(r.Email ?? "", r.Password ?? "", r.TotpCode, http.RequestAborted);
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.DisplayName)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.Ok(user);
        }).RequireRateLimiting(ApiSetup.LoginLimiter).AllowAnonymous();

        auth.MapPost("/logout", async (HttpContext http) =>
        {
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        }).AllowAnonymous();

        auth.MapGet("/me", async (ClaimsPrincipal u, AuthService s, CancellationToken ct) =>
            await s.GetAsync(u.UserId(), ct) is { } user ? Results.Ok(user) : Results.Unauthorized()).RequireAuthorization();

        auth.MapPost("/totp/setup", (ClaimsPrincipal u, AuthService s, CancellationToken ct) => s.BeginTotpSetupAsync(u.UserId(), ct)).RequireAuthorization();
        auth.MapPost("/totp/enable", (CodeRequest r, ClaimsPrincipal u, AuthService s, CancellationToken ct) => s.EnableTotpAsync(u.UserId(), r.Code ?? "", ct)).RequireAuthorization();
        auth.MapPost("/totp/disable", (PasswordRequest r, ClaimsPrincipal u, AuthService s, CancellationToken ct) => s.DisableTotpAsync(u.UserId(), r.Password ?? "", ct)).RequireAuthorization();
        auth.MapPost("/password", async (ChangePasswordRequest r, ClaimsPrincipal u, AuthService s, CancellationToken ct) =>
        {
            await s.ChangePasswordAsync(u.UserId(), r.Current ?? "", r.Next ?? "", ct);
            return Results.NoContent();
        }).RequireAuthorization();
    }
}
