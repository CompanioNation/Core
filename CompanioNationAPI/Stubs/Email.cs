using CompanioNation.Shared;

namespace CompanioNationAPI;

/// <summary>
/// Simple email facade that can be swapped for the real implementation in CompanioNationServices.
/// Centralizes the unsubscribe contract for USER-FACING mail: opt-out gating, the Gmail
/// one-click <c>List-Unsubscribe</c> headers, and the visible footer unsubscribe link.
/// ADMIN/operational alerts go through <see cref="SendAdminEmailAsync"/> and deliberately
/// carry NO unsubscribe machinery; they default to the configured admin mailbox.
/// </summary>
public static class Email
{
    public static IEmailSender Implementation { get; set; } = new DefaultEmailSender();

    /// <summary>
    /// Shared secret used to mint/verify unsubscribe tokens (see
    /// <see cref="SecureUrlPayload.SecretEnvironmentVariable"/>). Assigned at startup by the
    /// host; when empty, the unsubscribe header/footer are omitted but mail still sends.
    /// </summary>
    public static string LinkSecret { get; set; } = string.Empty;

    /// <summary>Environment variable holding the operational admin mailbox for admin alerts.</summary>
    public const string AdminEmailEnvironmentVariable = "COMPANIONATION_ADMIN_EMAIL";

    /// <summary>Fallback admin mailbox used when the environment variable is unset.</summary>
    public const string DefaultAdminEmail = "errors@companionation.com";

    /// <summary>
    /// The configured admin mailbox for admin/operational alerts: the value of
    /// <see cref="AdminEmailEnvironmentVariable"/>, or <see cref="DefaultAdminEmail"/> when
    /// unset. The single source of truth for where admin mail goes.
    /// </summary>
    public static string AdminAddress
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable(AdminEmailEnvironmentVariable);
            return string.IsNullOrWhiteSpace(configured) ? DefaultAdminEmail : configured.Trim();
        }
    }

    /// <summary>
    /// Sends an ADMIN/operational alert (error reports, maintenance summaries, fallback
    /// notices, feedback) with NO unsubscribe footer/header and no opt-out gating. Defaults
    /// to the configured <see cref="AdminAddress"/>; pass <paramref name="to"/> to target a
    /// different operational mailbox (e.g. feedback@). Tagged <see cref="EmailMessageKind.System"/>.
    /// </summary>
    public static Task<bool> SendAdminEmailAsync(string subject, string textBody, string htmlBody, string? to = null)
        => Implementation.SendEmailAsync(string.IsNullOrWhiteSpace(to) ? AdminAddress : to.Trim(), subject, textBody, htmlBody, kind: EmailMessageKind.System);

    /// <summary>
    /// Sends an OPTIONAL (non-essential) USER-FACING email with an HTML and plain-text body.
    /// Honors the recipient's opt-out flag, which the CALLER supplies from the already-loaded
    /// <see cref="UserDetails.EmailsEnabled"/> - never by re-querying the database. Attaches
    /// the one-click <c>List-Unsubscribe</c> headers and footer link.
    /// </summary>
    public static Task<bool> SendEmailAsync(string to, string subject, string textBody, string htmlBody, bool emailsEnabled, int userId)
    {
        // Recipient unsubscribed: skip. Report success so callers never surface a
        // failure for a user who asked not to be emailed.
        if (!emailsEnabled) return Task.FromResult(true);

        return SendUserFacingAsync(to, subject, textBody, htmlBody, userId);
    }

    /// <summary>
    /// Sends a MANDATORY USER-FACING email (signup verification, welcome, password reset,
    /// email change, and anything the user explicitly requested). This path ALWAYS sends,
    /// NEVER consults the opt-out flag, and carries NO unsubscribe header/footer: mandatory
    /// account mail cannot be unsubscribed from. Only optional user-facing mail carries
    /// unsubscribe machinery.
    /// </summary>
    public static Task<bool> SendMandatoryEmailAsync(string to, string subject, string textBody, string htmlBody)
        => Implementation.SendEmailAsync(to, subject, textBody, htmlBody, kind: EmailMessageKind.UserFacing);

    private static Task<bool> SendUserFacingAsync(string to, string subject, string textBody, string htmlBody, int userId)
    {
        string? token = EmailUnsubscribe.CreateToken(userId, to, LinkSecret);
        return Implementation.SendEmailAsync(
            to,
            subject,
            AppendTextFooter(textBody, token),
            AppendHtmlFooter(htmlBody, token),
            BuildUnsubscribeHeaders(token),
            EmailMessageKind.UserFacing);
    }

    /// <summary>
    /// Sends a plain-text-only INTERNAL message (the error pipeline and the admin email test).
    /// Tagged <see cref="EmailMessageKind.System"/>.
    /// </summary>
    public static Task<bool> SendTextEmailAsync(string to, string subject, string textBody)
    {
        return Implementation.SendTextEmailAsync(to, subject, textBody, EmailMessageKind.System);
    }

    private static string AppendTextFooter(string textBody, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return textBody;

        string url = EmailUnsubscribe.FooterUrl(Util.SiteBaseUrl, token);
        string footer = $"\r\n\r\n---\r\nUnsubscribe: {url}\r\n";
        return (textBody ?? string.Empty) + footer;
    }

    private static string AppendHtmlFooter(string htmlBody, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return htmlBody;

        string url = EmailUnsubscribe.FooterUrl(Util.SiteBaseUrl, token);
        string footer =
            "<hr style=\"border:0;border-top:1px solid #dddddd;margin:20px 0;\" />" +
            "<p style=\"font-size:12px;color:#999999;text-align:center;\">" +
            $"<a href=\"{url}\" style=\"color:#999999;\">Unsubscribe</a> from CompanioNation&#8482; email." +
            "</p>";
        return (htmlBody ?? string.Empty) + footer;
    }

    private static IReadOnlyDictionary<string, string>? BuildUnsubscribeHeaders(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;

        string oneClickUrl = EmailUnsubscribe.OneClickUrl(Util.SiteBaseUrl, token);
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["List-Unsubscribe"] = $"<{oneClickUrl}>",
            ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click"
        };
    }
}

/// <summary>
/// Email delivery contract. Callers decide the content format explicitly:
/// <see cref="SendEmailAsync"/> is for messages with a real HTML body, and
/// <see cref="SendTextEmailAsync"/> is for plain-text-only messages (e.g. the error
/// pipeline). Never pass plain text in the HTML parameter. The optional
/// <paramref name="headers"/> dictionary carries custom email headers (e.g. the
/// Gmail one-click <c>List-Unsubscribe</c> pair).
/// </summary>
public interface IEmailSender
{
    Task<bool> SendEmailAsync(string to, string subject, string textBody, string htmlBody, IReadOnlyDictionary<string, string>? headers = null, EmailMessageKind kind = EmailMessageKind.UserFacing);
    Task<bool> SendTextEmailAsync(string to, string subject, string textBody, EmailMessageKind kind = EmailMessageKind.UserFacing);
}

internal sealed class DefaultEmailSender : IEmailSender
{
    public Task<bool> SendEmailAsync(string to, string subject, string textBody, string htmlBody, IReadOnlyDictionary<string, string>? headers = null, EmailMessageKind kind = EmailMessageKind.UserFacing)
    {
        Console.WriteLine($"[Email stub] To: {to}, Subject: {subject} ({kind})");
        return Task.FromResult(true);
    }

    public Task<bool> SendTextEmailAsync(string to, string subject, string textBody, EmailMessageKind kind = EmailMessageKind.UserFacing)
    {
        Console.WriteLine($"[Email stub] To: {to}, Subject: {subject} ({kind})");
        return Task.FromResult(true);
    }
}
