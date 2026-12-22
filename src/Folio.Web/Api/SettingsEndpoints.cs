using System.Security.Claims;
using Folio.Web.Services;
using Microsoft.AspNetCore.Identity;

namespace Folio.Web.Api;

/// <summary>Server settings an admin changes on the admin page instead of in appsettings.</summary>
public static class SettingsEndpoints
{
    /// <summary>What to change; anything left out stays as it is.</summary>
    public record SettingsInput(bool? AllowRegistration, int? MaxUploadMb, int? BackupHours, int? BackupKeep, int? TtsCacheMb, int? TtsConcurrent);

    /// <summary>The mail server. Leave Password out to keep the saved one; send "" to remove it.</summary>
    public record SmtpInput(string? Host, int? Port, string? Username, string? Password, string? From);

    public record TestEmailInput(string? To);

    public static void MapSettingsApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/admin")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

        api.MapGet("/settings", async (ServerSettings settings) => Results.Ok(await DescribeAsync(settings)));
        api.MapPut("/settings", SaveAsync);
        api.MapPut("/settings/email", SaveEmailAsync);
        api.MapPost("/settings/email/test", TestEmailAsync);
    }

    private static async Task<object> DescribeAsync(ServerSettings settings)
    {
        var smtp = await settings.SmtpAsync();
        return new
        {
            allowRegistration = await settings.AllowRegistrationAsync(),
            maxUploadMb = await settings.NumberAsync(NumberSetting.MaxUploadMb),
            backupHours = await settings.NumberAsync(NumberSetting.BackupHours),
            backupKeep = await settings.NumberAsync(NumberSetting.BackupKeep),
            ttsCacheMb = await settings.NumberAsync(NumberSetting.TtsCacheMb),
            ttsConcurrent = await settings.NumberAsync(NumberSetting.TtsConcurrent),
            emailConfigured = smtp.Configured,
            // The password itself never leaves the server.
            email = new { host = smtp.Host, port = smtp.Port, username = smtp.Username, from = smtp.From, hasPassword = !string.IsNullOrEmpty(smtp.Password) },
        };
    }

    private static async Task<IResult> SaveAsync(SettingsInput body, ServerSettings settings, NarrationService narration)
    {
        (NumberSetting Setting, int? Value, string Name)[] numbers =
        [
            (NumberSetting.MaxUploadMb, body.MaxUploadMb, "The largest upload"),
            (NumberSetting.BackupHours, body.BackupHours, "Hours between backups"),
            (NumberSetting.BackupKeep, body.BackupKeep, "Backups to keep"),
            (NumberSetting.TtsCacheMb, body.TtsCacheMb, "Space for saved audio"),
            (NumberSetting.TtsConcurrent, body.TtsConcurrent, "Passages voiced at once"),
        ];
        // Check everything first, so a mistake in one doesn't save half of them.
        foreach (var (setting, value, name) in numbers)
            if (value is { } v && !setting.Allows(v))
                return Results.BadRequest(new { error = $"{name} must be between {setting.Min} and {setting.Max}." });
        foreach (var (setting, value, _) in numbers)
            if (value is { } v) await settings.SetNumberAsync(setting, v);
        if (body.AllowRegistration is { } allow) await settings.SetAllowRegistrationAsync(allow);
        if (body.TtsCacheMb is { } mb) narration.Prune(mb); // a smaller limit frees the space now
        return Results.Ok(await DescribeAsync(settings));
    }

    private static async Task<IResult> SaveEmailAsync(SmtpInput body, ServerSettings settings)
    {
        string? host = body.Host?.Trim(), from = body.From?.Trim();
        var port = body.Port ?? 587;
        if (!string.IsNullOrEmpty(host))
        {
            if (host.Length > 255 || Uri.CheckHostName(host) == UriHostNameType.Unknown) return Results.BadRequest(new { error = "Enter the mail server's name, like smtp.example.com." });
            if (port is < 1 or > 65535) return Results.BadRequest(new { error = "The port must be between 1 and 65535." });
            if (!MimeKit.MailboxAddress.TryParse(from ?? "", out _)) return Results.BadRequest(new { error = "Enter the address emails come from, like Folio <folio@example.com>." });
        }
        await settings.SetSmtpAsync(new SmtpOptions { Host = host, Port = port, Username = body.Username?.Trim(), Password = body.Password, From = from });
        return Results.Ok(await DescribeAsync(settings));
    }

    private static async Task<IResult> TestEmailAsync(TestEmailInput body, ClaimsPrincipal me, UserManager<IdentityUser> users, ServerSettings settings, EmailSender email)
    {
        if (!(await settings.SmtpAsync()).Configured) return Results.Conflict(new { error = "Save a mail server first." });
        var to = string.IsNullOrWhiteSpace(body.To) ? (await users.GetUserAsync(me))?.Email : body.To.Trim();
        if (!MimeKit.MailboxAddress.TryParse(to ?? "", out _)) return Results.BadRequest(new { error = "Enter an email address to send it to." });
        try
        {
            await email.SendEmailAsync(to!, "Folio test email", "<p>Email works on your Folio server. People can now reset their own passwords.</p>");
            return Results.Ok(new { to });
        }
        catch (Exception e) when (e is MailKit.ProtocolException or MailKit.CommandException or MailKit.Security.AuthenticationException
            or MailKit.Security.SslHandshakeException or System.Net.Sockets.SocketException or IOException or TimeoutException or OperationCanceledException)
        {
            return Results.Json(new { error = $"The mail server didn't take it: {e.Message}" }, statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
