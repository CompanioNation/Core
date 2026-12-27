using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CompanioNationAPI
{
    /// <summary>
    /// Verifies Amazon SNS HTTP(S) notification signatures per the AWS SNS signature
    /// algorithm (SHA1 for SignatureVersion 1, SHA256 for SignatureVersion 2), so the SES
    /// event endpoint only trusts messages actually sent by AWS SNS and not an imposter
    /// POSTing to the public URL.
    /// </summary>
    public static class SnsNotificationVerifier
    {
        // Every SNS signing certificate is hosted at sns.<region>.amazonaws.com (commercial
        // and GovCloud) or sns.<region>.amazonaws.com.cn (China). Restricting the host to this
        // shape means the cert can only be fetched from an AWS-controlled endpoint.
        private static readonly Regex SnsHostPattern = new(
            @"^sns\.[a-z0-9-]+\.amazonaws\.com(\.cn)?$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>True when the URI is an HTTPS URL on an AWS SNS host.</summary>
        public static bool IsAwsSnsUrl(Uri uri)
            => uri.Scheme == Uri.UriSchemeHttps && SnsHostPattern.IsMatch(uri.Host);

        public static async Task<bool> VerifyAsync(JsonElement message, HttpClient httpClient)
        {
            if (!message.TryGetProperty("SignatureVersion", out JsonElement versionElement)
                || versionElement.GetString() is not string version
                || version is not ("1" or "2"))
            {
                return false;
            }

            if (!message.TryGetProperty("SigningCertURL", out JsonElement certUrlElement)
                || certUrlElement.GetString() is not string certUrl
                || !Uri.TryCreate(certUrl, UriKind.Absolute, out Uri? certUri)
                || !IsAwsSnsUrl(certUri))
            {
                return false;
            }

            if (!message.TryGetProperty("Signature", out JsonElement signatureElement)
                || signatureElement.GetString() is not string signature)
            {
                return false;
            }

            try
            {
                using HttpResponseMessage certResponse = await httpClient.GetAsync(certUri);
                if (!certResponse.IsSuccessStatusCode)
                {
                    return false;
                }

                byte[] certBytes = await certResponse.Content.ReadAsByteArrayAsync();
                using X509Certificate2 certificate = X509CertificateLoader.LoadCertificate(certBytes);
                return VerifySignature(message, version, signature, certificate);
            }
            catch
            {
                // A malformed signature, an unreadable certificate, or a fetch failure must
                // all fail closed: never accept a message we cannot positively authenticate.
                return false;
            }
        }

        /// <summary>
        /// Verifies the message's Base64 signature against the supplied signing certificate
        /// using the hash named by <paramref name="version"/> (1 = SHA1, 2 = SHA256).
        /// </summary>
        internal static bool VerifySignature(JsonElement message, string version, string signature, X509Certificate2 certificate)
        {
            string? stringToSign = BuildStringToSign(message);
            if (string.IsNullOrEmpty(stringToSign))
            {
                return false;
            }

            HashAlgorithmName hashAlgorithm = version == "2" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;

            try
            {
                using RSA? rsa = certificate.GetRSAPublicKey();
                if (rsa is null)
                {
                    return false;
                }

                byte[] signatureBytes = Convert.FromBase64String(signature);
                byte[] dataBytes = Encoding.UTF8.GetBytes(stringToSign);
                return rsa.VerifyData(dataBytes, signatureBytes, hashAlgorithm, RSASignaturePadding.Pkcs1);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Builds the exact string AWS signs: each required field as
        /// <c>FieldName\nValue\n</c> in the fixed AWS field order for the message type.
        /// Returns null when a required field is missing (an unverifiable message).
        /// </summary>
        internal static string? BuildStringToSign(JsonElement message)
        {
            string? type = GetString(message, "Type");
            if (string.IsNullOrEmpty(type))
            {
                return null;
            }

            // AWS specifies a fixed field order per message type. Notification carries an
            // optional Subject; the confirmation types carry SubscribeURL and Token instead.
            string[] fields = type is "SubscriptionConfirmation" or "UnsubscribeConfirmation"
                ? ["Message", "MessageId", "SubscribeURL", "Timestamp", "Token", "TopicArn", "Type"]
                : ["Message", "MessageId", "Subject", "Timestamp", "TopicArn", "Type"];

            var builder = new StringBuilder();

            foreach (string field in fields)
            {
                if (field == "Subject" && !message.TryGetProperty("Subject", out _))
                {
                    continue; // Subject is included only when present.
                }

                string? value = GetString(message, field);
                if (value is null)
                {
                    return null;
                }

                builder.Append(field).Append('\n').Append(value).Append('\n');
            }

            return builder.ToString();
        }

        private static string? GetString(JsonElement message, string propertyName)
        {
            if (!message.TryGetProperty(propertyName, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return value.GetString();
        }
    }
}
