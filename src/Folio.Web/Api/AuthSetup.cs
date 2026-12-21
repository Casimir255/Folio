using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Folio.Web.Api;

public static class AuthSetup
{
    /// <summary>API policy: signed in with the website cookie, or with a bearer token (for the future Android app).</summary>
    public const string ApiPolicy = "api";
    public const string AdminPolicy = "admin";

    public static void AddFolioAuth(this IServiceCollection services)
    {
        services.AddDefaultIdentity<IdentityUser>(o =>
            {
                o.SignIn.RequireConfirmedAccount = false; // no mail server needed for a personal server
                o.Password.RequiredLength = 8;
                o.Password.RequireNonAlphanumeric = false;
                o.Lockout.MaxFailedAccessAttempts = 10;
            })
            .AddRoles<IdentityRole>()
            .AddUserManager<FolioUserManager>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddApiEndpoints();

        services.AddScoped<FolioUserManager>(sp => (FolioUserManager)sp.GetRequiredService<UserManager<IdentityUser>>());
        services.AddSingleton<EmailSender>();
        services.AddSingleton<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender>(sp => sp.GetRequiredService<EmailSender>());
        services.AddSingleton<IEmailSender<IdentityUser>>(sp => sp.GetRequiredService<EmailSender>());

        services.AddAuthentication().AddBearerToken(IdentityConstants.BearerScheme);

        services.ConfigureApplicationCookie(o =>
        {
            o.ExpireTimeSpan = TimeSpan.FromDays(30);
            o.SlidingExpiration = true;
            // API calls get a 401/403 instead of a redirect to the login page.
            o.Events.OnRedirectToLogin = ctx => ApiOr(ctx, StatusCodes.Status401Unauthorized);
            o.Events.OnRedirectToAccessDenied = ctx => ApiOr(ctx, StatusCodes.Status403Forbidden);
        });

        services.AddAuthorizationBuilder()
            .AddPolicy(ApiPolicy, p => p
                .AddAuthenticationSchemes(IdentityConstants.ApplicationScheme, IdentityConstants.BearerScheme)
                .RequireAuthenticatedUser())
            .AddPolicy(AdminPolicy, p => p
                .AddAuthenticationSchemes(IdentityConstants.ApplicationScheme, IdentityConstants.BearerScheme)
                .RequireRole(Roles.Admin));

        services.AddAntiforgery(o => o.HeaderName = "X-CSRF-TOKEN");
    }

    private static Task ApiOr(Microsoft.AspNetCore.Authentication.RedirectContext<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions> ctx, int status)
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
        {
            ctx.Response.StatusCode = status;
            return Task.CompletedTask;
        }
        ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Closes sign-up once the first account exists, unless Folio:AllowRegistration is true.
    /// Covers both the website's register page and the API's register endpoint.
    /// </summary>
    public static IApplicationBuilder UseRegistrationGate(this IApplicationBuilder app) =>
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            if (path.StartsWithSegments("/Identity/Account/Register", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWithSegments("/api/auth/register", StringComparison.OrdinalIgnoreCase))
            {
                var gate = ctx.RequestServices.GetRequiredService<RegistrationGate>();
                if (!await gate.IsOpenAsync())
                {
                    if (path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        await ctx.Response.WriteAsJsonAsync(new { error = "Registration is closed." });
                    }
                    else
                    {
                        ctx.Response.Redirect("/Identity/Account/Login?registrationClosed=true");
                    }
                    return;
                }
            }
            await next();
        });
}

public class RegistrationGate(UserManager<IdentityUser> users, ServerSettings settings)
{
    public async Task<bool> IsOpenAsync() =>
        !await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(users.Users) || await settings.AllowRegistrationAsync();
}

/// <summary>
/// Requests signed in with the website cookie must carry the antiforgery token on writes.
/// Bearer-token requests (mobile app) are not exposed to CSRF and skip the check.
/// </summary>
public class CookieAntiforgeryFilter(IAntiforgery antiforgery) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var method = http.Request.Method;
        var isWrite = !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method));
        var hasBearer = http.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

        if (isWrite && !hasBearer && !await antiforgery.IsRequestValidAsync(http))
            return Results.Problem("Missing or invalid antiforgery token.", statusCode: StatusCodes.Status400BadRequest);

        return await next(context);
    }
}
