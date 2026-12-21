using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using MimeKit;

namespace Folio.Web.Services;

public class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? From { get; set; }
    public bool Configured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);
}

/// <summary>
/// Sends account emails (password reset, email change) over SMTP. When SMTP isn't set up,
/// the message is written to the server log instead, so an admin can still find a reset link.
/// </summary>
public class EmailSender(IOptions<FolioOptions> options, ILogger<EmailSender> logger)
    : Microsoft.AspNetCore.Identity.UI.Services.IEmailSender, IEmailSender<IdentityUser>
{
    private SmtpOptions Smtp => options.Value.Smtp;

    public async Task SendEmailAsync(string email, string subject, string htmlMessage)
    {
        if (!Smtp.Configured)
        {
            logger.LogWarning("Email is not configured (Folio:Smtp). Message for {Email}: {Subject}\n{Body}", email, subject, htmlMessage);
            return;
        }

        var message = new MimeMessage();
        message.From.Add(MailboxAddress.Parse(Smtp.From));
        message.To.Add(MailboxAddress.Parse(email));
        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = htmlMessage }.ToMessageBody();

        using var client = new SmtpClient();
        await client.ConnectAsync(Smtp.Host, Smtp.Port, Smtp.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable);
        if (!string.IsNullOrEmpty(Smtp.Username)) await client.AuthenticateAsync(Smtp.Username, Smtp.Password);
        await client.SendAsync(new MailKit.SendRequest(message));
        await client.DisconnectAsync(true);
    }

    public Task SendConfirmationLinkAsync(IdentityUser user, string email, string confirmationLink) =>
        SendEmailAsync(email, "Confirm your Folio email", $"Confirm your email by <a href=\"{confirmationLink}\">clicking here</a>.");

    public Task SendPasswordResetLinkAsync(IdentityUser user, string email, string resetLink) =>
        SendEmailAsync(email, "Reset your Folio password", $"Reset your password by <a href=\"{resetLink}\">clicking here</a>.");

    public Task SendPasswordResetCodeAsync(IdentityUser user, string email, string resetCode) =>
        SendEmailAsync(email, "Reset your Folio password", $"Your password reset code is: {System.Net.WebUtility.HtmlEncode(resetCode)}");
}
