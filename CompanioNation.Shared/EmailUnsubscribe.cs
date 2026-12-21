using System;

namespace CompanioNation.Shared
{
    /// <summary>
    /// Stateless helpers for email unsubscription links. A single URL-safe token (minted
    /// with <see cref="SecureUrlPayload"/>) carries the recipient's account id and address
    /// so the unsubscribe endpoint/deep link can opt the user out without a login token.
    /// Both values are required and must match the same active account: a stale token from
    /// a deleted account can never opt out a later account that reuses the same email.
    /// Tokens are domain-separated by <see cref="Purpose"/> and expire after
    /// <see cref="TokenLifetime"/>.
    /// </summary>
    public static class EmailUnsubscribe
    {
        /// <summary>Domain-separation label for unsubscribe tokens.</summary>
        public const string Purpose = "EMAIL_UNSUBSCRIBE|v1";

        /// <summary>How long an emailed unsubscribe link remains valid.</summary>
        public static readonly TimeSpan TokenLifetime = TimeSpan.FromDays(30);

        private const char Separator = '|';

        /// <summary>
        /// Mints an opaque, authenticated unsubscribe token for a recipient account and
        /// address. Returns null when either value is missing so callers skip the
        /// header/footer.
        /// </summary>
        public static string? CreateToken(int userId, string email, string base64Secret)
        {
            if (userId <= 0 || string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(base64Secret))
                return null;

            string payload = $"{userId}{Separator}{email}";
            return SecureUrlPayload.Create(payload, Purpose, base64Secret);
        }

        /// <summary>
        /// Opens and validates an unsubscribe token, returning the recipient's account id
        /// and address when the token is genuine and unexpired.
        /// </summary>
        public static bool TryOpenToken(string? token, string base64Secret, out int userId, out string? email)
        {
            userId = 0;
            email = null;

            if (!SecureUrlPayload.TryOpen(token, Purpose, base64Secret, out string? payload, lifetime: TokenLifetime))
                return false;

            if (string.IsNullOrEmpty(payload))
                return false;

            int sep = payload.IndexOf(Separator);
            if (sep <= 0)
                return false; // Missing account id or malformed: reject.

            string idPart = payload.Substring(0, sep);
            email = payload.Substring(sep + 1);

            if (!int.TryParse(idPart, out int parsedId) || parsedId <= 0)
                return false;

            userId = parsedId;
            return !string.IsNullOrWhiteSpace(email);
        }

        /// <summary>The one-click (HTTP POST) unsubscribe URL for Gmail/other clients.</summary>
        public static string OneClickUrl(string baseUrl, string token)
            => $"{baseUrl.TrimEnd('/')}/api/unsubscribe/{Uri.EscapeDataString(token)}";

        /// <summary>The human-visible unsubscribe deep link rendered in the email footer.</summary>
        public static string FooterUrl(string baseUrl, string token)
            => $"{baseUrl.TrimEnd('/')}/Unsubscribe?token={Uri.EscapeDataString(token)}";
    }
}
