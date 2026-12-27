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
    /// host; optional mail is not sent when a token cannot be created.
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
    /// NEVER consults the opt-out flag, and carries NO unsubscribe header or link: mandatory
    /// account mail cannot be unsubscribed from. Only optional user-facing mail carries
    /// unsubscribe machinery.
    /// </summary>
    public static Task<bool> SendMandatoryEmailAsync(string to, string subject, string textBody, string htmlBody)
        => SendMandatoryEmailAsync(Implementation, to, subject, textBody, htmlBody);

    /// <summary>Sends mandatory user-facing mail through the specified queue sender.</summary>
    public static Task<bool> SendMandatoryEmailAsync(IEmailSender sender, string to, string subject, string textBody, string htmlBody)
        => sender.SendEmailAsync(to, subject, AppendTextFooter(textBody, null), AppendHtmlFooter(htmlBody, null), kind: EmailMessageKind.UserFacing);

    private static async Task<bool> SendUserFacingAsync(string to, string subject, string textBody, string htmlBody, int userId)
    {
        string? token = EmailUnsubscribe.CreateToken(userId, to, LinkSecret);
        if (string.IsNullOrWhiteSpace(token))
        {
            await ErrorLog.LogErrorMessage("Optional email could not be sent because an unsubscribe token could not be created.");
            return false;
        }

        return await Implementation.SendEmailAsync(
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

    private const string MailingAddress = "CompanioNation HQ, 405-1188 Pendrell Street, Vancouver, BC V6E 4P8, Canada";
    private const string MandatoryNotice = "This is a service email about an account or a request involving you. It is sent regardless of optional email preferences.";

    private static string AppendTextFooter(string textBody, string? token)
    {
        string site = Util.SiteBaseUrl.TrimEnd('/');
        string notice = token is null ? MandatoryNotice : $"Unsubscribe from optional emails: {EmailUnsubscribe.FooterUrl(site, token)}";
        return textBody + $"\r\n\r\n---\r\n{notice}\r\n\r\nCompanioNation | {site}\r\nPrivacy policy: {site}/PrivacyPolicy\r\nContact: {site}/Contact\r\n{MailingAddress}\r\n";
    }

    private static string AppendHtmlFooter(string htmlBody, string? token)
    {
        string site = Util.SiteBaseUrl.TrimEnd('/');
        string encodedSite = System.Net.WebUtility.HtmlEncode(site);
        string notice = token is null
            ? MandatoryNotice
            : $"<a href=\"{System.Net.WebUtility.HtmlEncode(EmailUnsubscribe.FooterUrl(site, token))}\">Unsubscribe</a> from optional emails.";
        string footer =
            "<div style=\"max-width:600px;margin:20px auto;color:#444444;font:14px/1.5 Arial,sans-serif;text-align:center;\">" +
            $"<p>{notice}</p>" +
            $"<p><a href=\"{encodedSite}/\">CompanioNation</a> | <a href=\"{encodedSite}/PrivacyPolicy\">Privacy policy</a> | <a href=\"{encodedSite}/Contact\">Contact</a></p>" +
            $"<p>{MailingAddress}</p></div>";
        string body = htmlBody ?? string.Empty;
        int bodyEnd = body.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return bodyEnd < 0 ? body + footer : body.Insert(bodyEnd, footer);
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
