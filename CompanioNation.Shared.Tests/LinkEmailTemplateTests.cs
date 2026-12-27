using CompanioNationAPI;

namespace CompanioNation.Shared.Tests;

public class LinkEmailTemplateTests
{
    [Theory]
    [InlineData("LinkInvite.html")]
    [InlineData("LinkInvite.txt")]
    [InlineData("LinkPhotoPending.html")]
    [InlineData("LinkPhotoPending.txt")]
    public void LinkTemplatesAreEmbedded(string filename)
    {
        using var stream = typeof(CompanioNationHub).Assembly.GetManifestResourceStream($"CompanioNationAPI.EmailTemplates.{filename}");
        Assert.NotNull(stream);
        Assert.True(stream.Length > 0);
    }

    [Fact]
    public void InviteHtmlContainsClickableConfirmationAndRejectionLinks()
    {
        using var stream = typeof(CompanioNationHub).Assembly.GetManifestResourceStream("CompanioNationAPI.EmailTemplates.LinkInvite.html");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        var html = reader.ReadToEnd();
        Assert.Contains("href=\"{BaseUrl}/auth/link/confirm?code={VerificationCode}\"", html);
        Assert.Contains("href=\"{BaseUrl}/auth/link/reject?code={VerificationCode}\"", html);
    }

    [Theory]
    [InlineData("WelcomeEmail.html", "{BaseUrl}/?email_verification_code={VerificationCode}")]
    [InlineData("WelcomeEmailOAuth.html", "{BaseUrl}/")]
    [InlineData("ResetPasswordEmail.html", "{BaseUrl}/ResetPassword?verification_code={VerificationCode}")]
    [InlineData("ChangeEmail.html", "{BaseUrl}/Settings?emailChangeCode={VerificationCode}")]
    [InlineData("LinkPhotoPending.html", "{BaseUrl}/Link")]
    public void WhenAccountEmailHasAnActionThenItsLinkIsClickable(string filename, string url)
    {
        using var stream = typeof(CompanioNationHub).Assembly.GetManifestResourceStream($"CompanioNationAPI.EmailTemplates.{filename}");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains($"href=\"{url}\"", reader.ReadToEnd());
    }

    [Theory]
    [InlineData("WelcomeEmail.html")]
    [InlineData("WelcomeEmail.txt")]
    [InlineData("WelcomeEmailOAuth.html")]
    [InlineData("WelcomeEmailOAuth.txt")]
    public void WhenWelcomeEmailIsSentThenItKeepsTheReferralSection(string filename)
    {
        using var stream = typeof(CompanioNationHub).Assembly.GetManifestResourceStream($"CompanioNationAPI.EmailTemplates.{filename}");
        Assert.NotNull(stream);
        using var reader = new StreamReader(stream);
        Assert.Contains("Invite new people", reader.ReadToEnd());
    }
}
