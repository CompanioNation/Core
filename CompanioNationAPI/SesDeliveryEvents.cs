using CompanioNation.Shared;
using System.Text.Json;

namespace CompanioNationAPI
{
    /// <summary>
    /// Reads Amazon SES delivery events (delivered through an SNS topic). Kept free of HTTP
    /// concerns so the mapping can be unit tested directly. The SNS envelope is unwrapped by
    /// the caller; this parses the SES event JSON carried in the SNS <c>Message</c> field.
    /// </summary>
    public static class SesDeliveryEventParser
    {
        public static List<EmailDeliveryEvent> Parse(string messageJson)
        {
            var results = new List<EmailDeliveryEvent>();

            using var document = JsonDocument.Parse(messageJson);
            JsonElement root = document.RootElement;

            if (!root.TryGetProperty("eventType", out JsonElement eventTypeElement))
            {
                return results;
            }

            string eventType = eventTypeElement.GetString() ?? string.Empty;

            switch (eventType)
            {
                case "Bounce":
                    ParseBounce(root, results);
                    break;
                case "Delivery":
                    ParseDelivery(root, results);
                    break;
                // Complaints are suppressed at the SES account level (the address is not
                // emailed again), and there is no EmailDeliveryState that describes an active
                // spam report without misdirecting the owner — so they are deliberately not
                // mapped to a state here.
            }

            return results;
        }

        private static void ParseBounce(JsonElement root, List<EmailDeliveryEvent> results)
        {
            if (!root.TryGetProperty("bounce", out JsonElement bounce))
            {
                return;
            }

            string bounceType = bounce.TryGetProperty("bounceType", out JsonElement bounceTypeElement)
                ? (bounceTypeElement.GetString() ?? "Undetermined")
                : "Undetermined";

            // A permanent bounce means the address is gone; transient and undetermined mean
            // "try again later" (uncertainty must never permanently mark a live address).
            EmailDeliveryState state = bounceType.Equals("Permanent", StringComparison.OrdinalIgnoreCase)
                ? EmailDeliveryState.PermanentFailure
                : EmailDeliveryState.TransientFailure;

            if (!bounce.TryGetProperty("bouncedRecipients", out JsonElement recipients)
                || recipients.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement recipient in recipients.EnumerateArray())
            {
                string? email = recipient.TryGetProperty("emailAddress", out JsonElement emailElement)
                    ? emailElement.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(email))
                {
                    continue;
                }

                results.Add(new EmailDeliveryEvent(email.Trim(), state, DescribeBounce(recipient, bounceType)));
            }
        }

        private static void ParseDelivery(JsonElement root, List<EmailDeliveryEvent> results)
        {
            if (!root.TryGetProperty("delivery", out JsonElement delivery)
                || !delivery.TryGetProperty("recipients", out JsonElement recipients)
                || recipients.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (JsonElement recipient in recipients.EnumerateArray())
            {
                string? email = recipient.ValueKind == JsonValueKind.String ? recipient.GetString() : null;
                if (string.IsNullOrWhiteSpace(email))
                {
                    continue;
                }

                results.Add(new EmailDeliveryEvent(email.Trim(), EmailDeliveryState.Delivered, null));
            }
        }

        private static string DescribeBounce(JsonElement recipient, string bounceType)
        {
            string? status = recipient.TryGetProperty("status", out JsonElement statusElement)
                ? statusElement.GetString()
                : null;

            string? diagnosticCode = recipient.TryGetProperty("diagnosticCode", out JsonElement diagnosticElement)
                ? diagnosticElement.GetString()
                : null;

            var parts = new List<string> { bounceType };
            if (!string.IsNullOrWhiteSpace(status))
            {
                parts.Add(status.Trim());
            }

            if (!string.IsNullOrWhiteSpace(diagnosticCode))
            {
                parts.Add(diagnosticCode.Trim());
            }

            return string.Join(": ", parts);
        }
    }
}
