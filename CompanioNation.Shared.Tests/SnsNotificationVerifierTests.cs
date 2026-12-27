using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using CompanioNationAPI;

namespace CompanioNation.Shared.Tests;

public class SnsNotificationVerifierTests
{
    private const string NotificationJson = """
        {
          "Type": "Notification",
          "Message": "hello",
          "MessageId": "id-1",
          "Subject": "subject",
          "Timestamp": "2026-01-01T00:00:00.000Z",
          "TopicArn": "arn:aws:sns:ca-central-1:123456789012:companionation-ses-events"
        }
        """;

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static (RSA Key, X509Certificate2 Certificate) CreateSigningPair()
    {
        RSA key = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=sns.ca-central-1.amazonaws.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        X509Certificate2 certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return (key, certificate);
    }

    [Fact]
    public void WhenNotificationHasSubjectThenStringToSignIncludesFieldNamesInOrder()
    {
        JsonElement message = Parse("""
            {
              "Type": "Notification",
              "Message": "hello",
              "MessageId": "id-1",
              "Subject": "subject",
              "Timestamp": "2026-01-01T00:00:00.000Z",
              "TopicArn": "arn:aws:sns:ca-central-1:123456789012:companionation-ses-events"
            }
            """);

        string? result = SnsNotificationVerifier.BuildStringToSign(message);

        Assert.Equal(
            "Message\nhello\nMessageId\nid-1\nSubject\nsubject\nTimestamp\n2026-01-01T00:00:00.000Z\nTopicArn\narn:aws:sns:ca-central-1:123456789012:companionation-ses-events\nType\nNotification\n",
            result);
    }

    [Fact]
    public void WhenNotificationHasNoSubjectThenSubjectLineIsOmitted()
    {
        JsonElement message = Parse("""
            {
              "Type": "Notification",
              "Message": "hello",
              "MessageId": "id-1",
              "Timestamp": "2026-01-01T00:00:00.000Z",
              "TopicArn": "arn:aws:sns:ca-central-1:123456789012:companionation-ses-events"
            }
            """);

        string? result = SnsNotificationVerifier.BuildStringToSign(message);

        Assert.DoesNotContain("Subject\n", result);
        Assert.Contains("MessageId\nid-1\nTimestamp\n", result);
    }

    [Fact]
    public void WhenSubscriptionConfirmationThenStringToSignUsesConfirmationFields()
    {
        JsonElement message = Parse("""
            {
              "Type": "SubscriptionConfirmation",
              "Message": "You have chosen to subscribe",
              "MessageId": "id-2",
              "SubscribeURL": "https://sns.ca-central-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc",
              "Timestamp": "2026-01-01T00:00:00.000Z",
              "Token": "abc",
              "TopicArn": "arn:aws:sns:ca-central-1:123456789012:companionation-ses-events"
            }
            """);

        string? result = SnsNotificationVerifier.BuildStringToSign(message);

        Assert.Contains("MessageId\nid-2\nSubscribeURL\nhttps://sns.ca-central-1.amazonaws.com/?Action=ConfirmSubscription&Token=abc\n", result);
        Assert.Contains("Timestamp\n2026-01-01T00:00:00.000Z\nToken\nabc\nTopicArn\n", result);
        Assert.EndsWith("Type\nSubscriptionConfirmation\n", result);
    }

    [Fact]
    public void WhenRequiredFieldIsMissingThenStringToSignIsNull()
    {
        JsonElement message = Parse("""
            { "Type": "Notification", "Message": "hello", "MessageId": "id-1" }
            """);

        Assert.Null(SnsNotificationVerifier.BuildStringToSign(message));
    }

    [Theory]
    [InlineData("https://sns.ca-central-1.amazonaws.com/SimpleNotificationService.pem", true)]
    [InlineData("https://sns.us-gov-west-1.amazonaws.com/SimpleNotificationService.pem", true)]
    [InlineData("https://sns.cn-north-1.amazonaws.com.cn/SimpleNotificationService.pem", true)]
    [InlineData("http://sns.ca-central-1.amazonaws.com/SimpleNotificationService.pem", false)]
    [InlineData("https://sns.ca-central-1.amazonaws.com.evil.example/SimpleNotificationService.pem", false)]
    [InlineData("https://evil.example/SimpleNotificationService.pem", false)]
    public void WhenCheckingSnsUrlThenOnlyAwsSnsHttpsUrlsAreAccepted(string url, bool expected)
    {
        Assert.Equal(expected, SnsNotificationVerifier.IsAwsSnsUrl(new Uri(url)));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void WhenSignatureMatchesThenVerifySignatureReturnsTrueAndWrongVersionFails(string version)
    {
        JsonElement message = Parse(NotificationJson);
        string? toSign = SnsNotificationVerifier.BuildStringToSign(message);
        Assert.NotNull(toSign);

        var (key, certificate) = CreateSigningPair();
        using (key)
        using (certificate)
        {
            HashAlgorithmName hashAlgorithm = version == "2" ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
            byte[] signature = key.SignData(Encoding.UTF8.GetBytes(toSign), hashAlgorithm, RSASignaturePadding.Pkcs1);
            string base64Signature = Convert.ToBase64String(signature);

            Assert.True(SnsNotificationVerifier.VerifySignature(message, version, base64Signature, certificate));

            string wrongVersion = version == "2" ? "1" : "2";
            Assert.False(SnsNotificationVerifier.VerifySignature(message, wrongVersion, base64Signature, certificate));
        }
    }

    [Fact]
    public void WhenMessageIsTamperedThenVerifySignatureReturnsFalse()
    {
        JsonElement original = Parse(NotificationJson);
        string toSign = SnsNotificationVerifier.BuildStringToSign(original)!;

        var (key, certificate) = CreateSigningPair();
        using (key)
        using (certificate)
        {
            byte[] signature = key.SignData(Encoding.UTF8.GetBytes(toSign), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            string base64Signature = Convert.ToBase64String(signature);

            JsonElement tampered = Parse(NotificationJson.Replace("hello", "evil"));

            Assert.False(SnsNotificationVerifier.VerifySignature(tampered, "2", base64Signature, certificate));
        }
    }

    [Fact]
    public void WhenSignatureIsMalformedThenVerifySignatureReturnsFalse()
    {
        JsonElement message = Parse(NotificationJson);
        var (key, certificate) = CreateSigningPair();
        using (key)
        using (certificate)
        {
            Assert.False(SnsNotificationVerifier.VerifySignature(message, "2", "not-base64!!!", certificate));
        }
    }

    [Theory]
    [InlineData("""{ "SignatureVersion": "3", "SigningCertURL": "https://sns.ca-central-1.amazonaws.com/cert.pem", "Signature": "abc", "Type": "Notification" }""")]
    [InlineData("""{ "SignatureVersion": "1", "SigningCertURL": "https://evil.example/cert.pem", "Signature": "abc", "Type": "Notification" }""")]
    [InlineData("""{ "SignatureVersion": "1", "SigningCertURL": "http://sns.ca-central-1.amazonaws.com/cert.pem", "Signature": "abc", "Type": "Notification" }""")]
    [InlineData("""{ "SignatureVersion": "1", "SigningCertURL": "https://sns.ca-central-1.amazonaws.com/cert.pem", "Type": "Notification" }""")]
    public async Task WhenMessageIsNotVerifiableThenVerifyReturnsFalseWithoutNetwork(string json)
    {
        JsonElement message = Parse(json);

        bool result = await SnsNotificationVerifier.VerifyAsync(message, new HttpClient());

        Assert.False(result);
    }
}
